using System.Runtime.InteropServices;
using HidSharp;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// 通过 Logitech HID++ 2.0 (feature 0x1814 Change Host, function 1 setCurrentHost) 切换
/// MX Master 3 / MX Keys 的多主机通道。macOS 用 IOKit HID；Windows 用 HidSharp。
/// 仅能控制当前连接在本机上的设备；需要相应的 HID 访问权限。
/// </summary>
public static class LogitechHidSwitcher
{
    public const string ModelMxMaster3 = "mx_master_3";
    public const string ModelMxKeys = "mx_keys";

    public sealed class Result
    {
        public bool Ok { get; set; }
        public string Error { get; set; } = "";
        public string Device { get; set; } = "";
        public int HostCount { get; set; }
        public int CurrentHost { get; set; }
        public int Channel { get; set; }
    }

    private const string IOKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8Encoding = 0x08000100;
    private const byte LongReport = 0x11;
    private const byte DirectDevice = 0xFF;
    private const byte SoftwareId = 0x0B;
    private const int OutputReportType = 1;
    private const int CfNumberInt = 9;

    [ThreadStatic] private static int _lastOpenRc;
    [ThreadStatic] private static bool _matchedDevice;
    [ThreadStatic] private static string _lastOpenError;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Path, byte Index)> WindowsReceiverCache = new(StringComparer.OrdinalIgnoreCase);

    private interface IHidSession : IDisposable
    {
        byte GetChangeHostFeature();
        byte[] Request(byte featureIndex, byte function, byte[] args, double timeoutSeconds = 1.5);
        int Send(byte featureIndex, byte function, byte[] args);
    }

    private static string ModelToProduct(string model)
    {
        var m = (model ?? "").Trim().ToLowerInvariant();
        if (m == ModelMxKeys || m.Contains("mx keys")) return "MX Keys";
        if (m == ModelMxMaster3 || m.Contains("master 3") || m.Contains("master3")) return "MX Master 3";
        return "";
    }

    public static bool IsSupportedModel(string model) => ModelToProduct(model).Length > 0;

    /// <summary>读取指定型号当前连接状态与 HID++ 通道信息（只读，不切换）。</summary>
    public static Result Query(string model)
    {
        var r = new Result { Device = model ?? "" };
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows()) { r.Error = "仅 macOS / Windows 支持 Logitech HID++ 切换"; return r; }
        var product = ModelToProduct(model);
        if (product.Length == 0) { r.Error = $"不支持的设备型号：{model}（仅支持 MX Master 3 / MX Keys）"; return r; }
        string lastError = "";
        for (var attempt = 0; attempt < 4; attempt++)
        {
            using var session = OpenSessionWithRetry(product, out var fi, out var hostCount, out var currentHost, out var error);
            if (session != null)
            {
                r.Ok = true;
                r.HostCount = hostCount;
                r.CurrentHost = currentHost;
                r.Error = "";
                return r;
            }
            lastError = error;
            if (error.Contains("未找到") || error.Contains("无权限") || error.Contains("无法打开")) break;
            if (attempt < 3) Thread.Sleep(180);
        }
        r.Error = string.IsNullOrEmpty(lastError) ? $"未找到已连接的 {product}（HID++ 端点）" : lastError;
        return r;
    }

    /// <summary>切换指定型号到设备通道（channel 为 1-based：1=设备1、2=设备2、3=设备3）。</summary>
    public static Result SwitchTo(string model, int channel)
    {
        var r = new Result { Device = model ?? "", Channel = channel };
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows()) { r.Error = "仅 macOS / Windows 支持 Logitech HID++ 切换"; return r; }
        var product = ModelToProduct(model);
        if (product.Length == 0) { r.Error = $"不支持的设备型号：{model}（仅支持 MX Master 3 / MX Keys）"; return r; }
        string lastError = "";
        for (var attempt = 0; attempt < 4; attempt++)
        {
            using var session = OpenSessionWithRetry(product, out var fi, out var hostCount, out var currentHost, out var error);
            if (session == null)
            {
                lastError = error;
                if (error.Contains("未找到") || error.Contains("无权限") || error.Contains("无法打开")) break;
                if (attempt < 3) { Thread.Sleep(180); continue; }
                break;
            }
            r.HostCount = hostCount;
            r.CurrentHost = currentHost;
            if (channel < 1 || channel > hostCount)
            {
                r.Ok = false;
                r.Error = $"设备通道 {channel} 超出范围（1..{hostCount}）";
                return r;
            }
            if (currentHost == channel - 1)
            {
                r.Ok = true;
                r.Error = "";
                return r;
            }
            var rc = session.Send(fi, 0x01, new[] { (byte)(channel - 1) });
            if (OperatingSystem.IsWindows())
            {
                // Windows 接收器切换后设备索引需 1~3 秒才断开；直接在原 session 上轮询 getHostInfo 确认，
                // 不再重新枚举/探测 DeviceName，避免十几秒延迟
                Thread.Sleep(120);
                var left = false;
                for (var poll = 0; poll < 12; poll++)
                {
                    var info = session.Request(fi, 0x00, Array.Empty<byte>(), 0.35);
                    if (info == null)
                    {
                        // 可能设备已离开（无响应）或瞬时超时；再确认一次
                        var info2 = session.Request(fi, 0x00, Array.Empty<byte>(), 0.35);
                        if (info2 == null) { left = true; break; }
                        info = info2;
                    }
                    if (info.Length > 5 && info[5] == channel - 1) { left = true; break; }
                    Thread.Sleep(250);
                }
                if (left) { r.Ok = true; r.Error = ""; return r; }
                lastError = rc != 0 ? $"HID++ setCurrentHost 失败 rc=0x{rc:X8}" : $"设备仍在设备{(r.CurrentHost + 1)}，切换未生效";
            }
            else
            {
                // macOS 蓝牙设备切换后通常立即从 HID 列表消失
                Thread.Sleep(rc == 0 ? 150 : 250);
                Result after = null;
                for (var poll = 0; poll < 6; poll++)
                {
                    after = Query(model);
                    if (!after.Ok && after.Error.Contains("未找到")) { r.Ok = true; r.Error = ""; return r; }
                    if (after.Ok && after.CurrentHost == channel - 1) { r.Ok = true; r.Error = ""; return r; }
                    if (poll < 5) Thread.Sleep(250);
                }
                lastError = rc != 0
                    ? $"HID++ setCurrentHost 失败 rc=0x{rc:X8}"
                    : (after != null && after.Ok ? $"设备仍在设备{after.CurrentHost + 1}，切换未生效" : $"切换后确认失败：{after?.Error}");
            }
            if (attempt < 3) Thread.Sleep(180);
        }
        r.Ok = false;
        r.Error = lastError;
        return r;
    }

    private static IHidSession OpenSessionWithRetry(string product, out byte featureIndex, out int hostCount, out int currentHost, out string error)
    {
        featureIndex = 0;
        hostCount = 0;
        currentHost = -1;
        error = "";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            _lastOpenRc = 0; _matchedDevice = false; _lastOpenError = "";
            var session = OpenDevice(product);
            if (session == null)
            {
                if (!string.IsNullOrEmpty(_lastOpenError))
                {
                    error = _lastOpenError;
                    return null;
                }
                error = $"未找到已连接的 {product}（HID++ 端点）";
                return null;
            }
            var fi = session.GetChangeHostFeature();
            if (fi != 0)
            {
                var info = session.Request(fi, 0x00, Array.Empty<byte>(), 2.0);
                if (info != null && info.Length > 5 && info[4] > 0)
                {
                    featureIndex = fi;
                    hostCount = info[4];
                    currentHost = info[5];
                    return session;
                }
            }
            session.Dispose();
            error = $"{product} HID++ Change Host 无响应（可能休眠/被占用）";
            if (attempt < 2) Thread.Sleep(220);
        }
        return null;
    }

    private static IHidSession OpenDevice(string productName)
    {
        if (OperatingSystem.IsWindows()) return OpenWindowsDevice(productName);
        return OpenMacDevice(productName);
    }

    // ───────────────────────── Windows (HidSharp) ─────────────────────────

    private static IHidSession OpenWindowsDevice(string productName)
    {
        try
        {
            foreach (var dev in DeviceList.Local.GetHidDevices(0x046D, null, null, null))
            {
                string product = "";
                try { product = dev.GetProductName() ?? ""; } catch { product = ""; }
                int maxOut = 0, maxIn = 0;
                try { maxOut = dev.GetMaxOutputReportLength(); maxIn = dev.GetMaxInputReportLength(); } catch { continue; }
                if (maxOut < 20) continue;
                var path = "";
                try { path = dev.DevicePath ?? ""; } catch { }
                bool isReceiver = product.Contains("Receiver", StringComparison.OrdinalIgnoreCase)
                    || path.Contains("pid_c52b", StringComparison.OrdinalIgnoreCase)
                    || path.Contains("pid_c534", StringComparison.OrdinalIgnoreCase);
                if (!isReceiver && !product.Contains(productName, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (!dev.TryOpen(out HidStream stream)) continue;
                    stream.ReadTimeout = 1500;
                    stream.WriteTimeout = 1500;
                    if (isReceiver)
                    {
                        var devPath = path ?? "";
                        // 已缓存接收器路径+设备索引：只验证该索引，快速失败/命中，避免每次扫描 1..6 造成等待
                        if (WindowsReceiverCache.TryGetValue(productName, out var cached))
                        {
                            if (string.Equals(cached.Path, devPath, StringComparison.OrdinalIgnoreCase))
                            {
                                var probe = new WindowsSession(stream, product, maxOut, maxIn, cached.Index);
                                var cachedName = ReadWindowsDeviceName(probe, 0.35);
                                if (!string.IsNullOrEmpty(cachedName) && cachedName.Contains(productName, StringComparison.OrdinalIgnoreCase))
                                {
                                    _matchedDevice = true;
                                    return probe;
                                }
                                stream.Dispose();
                                return null;
                            }
                            // 接收器路径变化（重新插拔）时丢弃旧缓存后继续扫描
                            WindowsReceiverCache.TryRemove(productName, out _);
                        }
                        // 通过 Unifying/Bolt 接收器：设备索引 1..6；逐个用 DeviceName 特性(0x0005)识别型号
                        for (byte idx = 1; idx <= 6; idx++)
                        {
                            var probe = new WindowsSession(stream, product, maxOut, maxIn, idx);
                            var name = ReadWindowsDeviceName(probe, 0.35);
                            if (!string.IsNullOrEmpty(name) && name.Contains(productName, StringComparison.OrdinalIgnoreCase))
                            {
                                _matchedDevice = true;
                                WindowsReceiverCache[productName] = (devPath, idx);
                                return probe;
                            }
                        }
                        stream.Dispose();
                    }
                    else
                    {
                        _matchedDevice = true;
                        var session = new WindowsSession(stream, product, maxOut, maxIn, DirectDevice);
                        if (session.GetChangeHostFeature() != 0) return session;
                        session.Dispose();
                    }
                }
                catch (Exception ex) { _lastOpenError = $"无法打开 Logitech HID 接口：{ex.Message}"; }
            }
        }
        catch (Exception ex) { _lastOpenError = $"枚举 HID 设备失败：{ex.Message}"; }
        return null;
    }

    /// <summary>HID++ 2.0 DeviceName (0x0005)：返回设备型号名；接收器通道未配对时返回空。</summary>
    private static string ReadWindowsDeviceName(WindowsSession probe, double timeoutSeconds = 0.8)
    {
        try
        {
            var root = probe.Request(0x00, 0x00, new byte[] { 0x00, 0x05 }, timeoutSeconds);
            if (root == null || root.Length <= 4 || root[4] == 0) return "";
            var fi = root[4];
            var lenReply = probe.Request(fi, 0x00, Array.Empty<byte>(), timeoutSeconds);
            if (lenReply == null || lenReply.Length <= 4) return "";
            int len = Math.Min((int)lenReply[4], 64);
            var bytes = new List<byte>();
            int offset = 0;
            while (offset < len)
            {
                var frag = probe.Request(fi, 0x01, new[] { (byte)offset }, timeoutSeconds);
                if (frag == null || frag.Length <= 4) break;
                int take = Math.Min(len - offset, Math.Min(16, frag.Length - 4));
                for (var i = 0; i < take; i++) bytes.Add(frag[4 + i]);
                offset += take;
                if (take == 0) break;
            }
            return System.Text.Encoding.UTF8.GetString(bytes.ToArray()).Trim('\0').Trim();
        }
        catch { return ""; }
    }

    private sealed class WindowsSession : IHidSession
    {
        private readonly HidStream _stream;
        private readonly int _outLen;
        private readonly int _inLen;
        private readonly byte[] _readBuf;
        private readonly string _product;
        private readonly byte _deviceIndex;

        public WindowsSession(HidStream stream, string product, int maxOut, int maxIn, byte deviceIndex)
        {
            _stream = stream;
            _product = product;
            _outLen = Math.Max(20, maxOut);
            _inLen = Math.Max(64, maxIn);
            _readBuf = new byte[_inLen];
            _deviceIndex = deviceIndex;
        }

        public int Send(byte featureIndex, byte function, byte[] args)
        {
            var report = new byte[_outLen];
            report[0] = LongReport;
            report[1] = _deviceIndex;
            report[2] = featureIndex;
            report[3] = (byte)((function << 4) | SoftwareId);
            for (var i = 0; i < args.Length && i < 16; i++) report[4 + i] = args[i];
            try
            {
                _stream.Write(report);
                return 0;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        private byte[] ReadReply(byte featureIndex, byte functionByte, double timeoutSeconds)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    var remaining = Math.Max(50, (int)((deadline - DateTime.UtcNow).TotalMilliseconds));
                    _stream.ReadTimeout = Math.Min(1500, remaining);
                    var n = _stream.Read(_readBuf, 0, _readBuf.Length);
                    if (n <= 0) continue;
                    var bytes = new byte[n];
                    Buffer.BlockCopy(_readBuf, 0, bytes, 0, n);
                    if (bytes[0] != LongReport)
                    {
                        var fixedBytes = new byte[n + 1];
                        fixedBytes[0] = LongReport;
                        Buffer.BlockCopy(bytes, 0, fixedBytes, 1, n);
                        bytes = fixedBytes;
                    }
                    if (bytes.Length < 7 || bytes[1] != _deviceIndex) continue;
                    if (bytes[2] == 0xFF && bytes[3] == featureIndex) return null;
                    if (bytes[2] == featureIndex && bytes[3] == functionByte) return bytes;
                }
                catch (TimeoutException) { return null; }
                catch (Exception) { return null; }
            }
            return null;
        }

        public byte[] Request(byte featureIndex, byte function, byte[] args, double timeoutSeconds = 1.5)
        {
            if (Send(featureIndex, function, args) != 0) return null;
            return ReadReply(featureIndex, (byte)((function << 4) | SoftwareId), timeoutSeconds);
        }

        public byte GetChangeHostFeature()
        {
            var root = Request(0x00, 0x00, new byte[] { 0x18, 0x14 }, 1.5);
            return root != null && root.Length > 4 ? root[4] : (byte)0;
        }

        public void Dispose()
        {
            try { _stream.Dispose(); } catch { }
        }
    }

    // ───────────────────────── macOS (IOKit HID) ─────────────────────────

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void InputReportCallback(IntPtr context, int result, IntPtr sender, uint type, uint reportID, IntPtr report, nint reportLength);

    [DllImport(IOKit)] private static extern IntPtr IOHIDManagerCreate(IntPtr allocator, uint options);
    [DllImport(IOKit)] private static extern void IOHIDManagerSetDeviceMatching(IntPtr manager, IntPtr matching);
    [DllImport(IOKit)] private static extern IntPtr IOHIDManagerCopyDevices(IntPtr manager);
    [DllImport(IOKit)] private static extern IntPtr IOHIDDeviceGetProperty(IntPtr device, IntPtr key);
    [DllImport(IOKit)] private static extern int IOHIDDeviceOpen(IntPtr device, uint options);
    [DllImport(IOKit)] private static extern int IOHIDRequestAccess(int requestType);
    [DllImport(IOKit)] private static extern int IOHIDDeviceClose(IntPtr device, uint options);
    [DllImport(IOKit, CallingConvention = CallingConvention.Cdecl)] private static extern int IOHIDDeviceSetReport(IntPtr device, int reportType, nint reportID, IntPtr report, nint reportLength);
    [DllImport(IOKit)] private static extern void IOHIDDeviceRegisterInputReportCallback(IntPtr device, IntPtr report, nint reportLength, InputReportCallback callback, IntPtr context);
    [DllImport(IOKit)] private static extern void IOHIDDeviceScheduleWithRunLoop(IntPtr device, IntPtr runLoop, IntPtr runLoopMode);
    [DllImport(IOKit)] private static extern void IOHIDDeviceUnscheduleFromRunLoop(IntPtr device, IntPtr runLoop, IntPtr runLoopMode);

    [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateWithCString(IntPtr alloc, string cStr, uint encoding);
    [DllImport(CoreFoundation)] private static extern int CFGetTypeID(IntPtr cf);
    [DllImport(CoreFoundation)] private static extern int CFStringGetTypeID();
    [DllImport(CoreFoundation)] private static extern int CFNumberGetTypeID();
    [DllImport(CoreFoundation)] private static extern bool CFNumberGetValue(IntPtr number, int type, out int value);
    [DllImport(CoreFoundation)] private static extern bool CFStringGetCString(IntPtr str, byte[] buffer, nint bufferSize, uint encoding);
    [DllImport(CoreFoundation)] private static extern IntPtr CFNumberCreate(IntPtr alloc, int type, ref int value);
    [DllImport(CoreFoundation)] private static extern IntPtr CFDictionaryCreate(IntPtr alloc, IntPtr[] keys, IntPtr[] values, nint count, IntPtr keyCallbacks, IntPtr valueCallbacks);
    [DllImport(CoreFoundation)] private static extern nint CFSetGetCount(IntPtr set);
    [DllImport(CoreFoundation)] private static extern void CFSetGetValues(IntPtr set, [Out] IntPtr[] values);
    [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr cf);
    [DllImport(CoreFoundation)] private static extern IntPtr CFRetain(IntPtr cf);
    [DllImport(CoreFoundation)] private static extern IntPtr CFRunLoopGetCurrent();
    [DllImport(CoreFoundation)] private static extern int CFRunLoopRunInMode(IntPtr mode, double seconds, bool returnAfterSourceHandled);

    private static IHidSession OpenMacDevice(string productName)
    {
        var manager = IOHIDManagerCreate(IntPtr.Zero, 0);
        if (manager == IntPtr.Zero) return null;
        IntPtr key = MakeCFString("VendorID");
        int vendor = 0x046D;
        IntPtr num = CFNumberCreate(IntPtr.Zero, CfNumberInt, ref vendor);
        IntPtr dict = CFDictionaryCreate(IntPtr.Zero, new[] { key }, new[] { num }, 1, IntPtr.Zero, IntPtr.Zero);
        IOHIDManagerSetDeviceMatching(manager, dict);
        if (dict != IntPtr.Zero) CFRelease(dict);
        if (num != IntPtr.Zero) CFRelease(num);
        if (key != IntPtr.Zero) CFRelease(key);
        var set = IOHIDManagerCopyDevices(manager);
        if (set == IntPtr.Zero) { CFRelease(manager); return null; }
        try
        {
            var count = (int)CFSetGetCount(set);
            if (count <= 0) return null;
            var values = new IntPtr[count];
            CFSetGetValues(set, values);
            foreach (var dev in values)
            {
                if (dev == IntPtr.Zero) continue;
                if (GetIntProperty(dev, "VendorID") != 0x046D) continue;
                var product = GetStringProperty(dev, "Product");
                if (!product.Contains(productName, StringComparison.OrdinalIgnoreCase)) continue;
                if (GetIntProperty(dev, "MaxOutputReportSize") < 20) continue;
                CFRetain(dev);
                _matchedDevice = true;
                var s = new MacSession(dev, product);
                if (s.Open()) return s;
                s.Dispose();
            }
        }
        finally { CFRelease(set); CFRelease(manager); }
        if (_matchedDevice && _lastOpenRc != 0)
        {
            _lastOpenError = _lastOpenRc == unchecked((int)0xE00002C1) || _lastOpenRc == unchecked((int)0xE00002C5) || _lastOpenRc == unchecked((int)0xE00002C2)
                ? $"无权限访问 {productName} 的 HID 接口（请在 系统设置→隐私与安全性→输入监控 中允许 HomeAvServerHeadless / HomeAvDesktop 后重试；rc=0x{_lastOpenRc:X8}）"
                : $"无法打开 {productName} 的 HID 接口（rc=0x{_lastOpenRc:X8}）";
        }
        return null;
    }

    private static IntPtr MakeCFString(string s) => CFStringCreateWithCString(IntPtr.Zero, s, Utf8Encoding);

    private static string GetStringProperty(IntPtr dev, string key)
    {
        var k = MakeCFString(key);
        try
        {
            var v = IOHIDDeviceGetProperty(dev, k);
            if (v == IntPtr.Zero || CFGetTypeID(v) != CFStringGetTypeID()) return "";
            var buf = new byte[512];
            return CFStringGetCString(v, buf, buf.Length, Utf8Encoding) ? System.Text.Encoding.UTF8.GetString(buf).TrimEnd('\0') : "";
        }
        finally { CFRelease(k); }
    }

    private static int GetIntProperty(IntPtr dev, string key)
    {
        var k = MakeCFString(key);
        try
        {
            var v = IOHIDDeviceGetProperty(dev, k);
            if (v == IntPtr.Zero || CFGetTypeID(v) != CFNumberGetTypeID()) return 0;
            return CFNumberGetValue(v, CfNumberInt, out var n) ? n : 0;
        }
        finally { CFRelease(k); }
    }

    private sealed class MacSession : IHidSession
    {
        private readonly IntPtr _device;
        private readonly string _product;
        private readonly IntPtr _buffer;
        private readonly InputReportCallback _callback;
        private readonly IntPtr _runLoop;
        private readonly IntPtr _mode;
        private byte[] _response;
        private bool _opened;
        private bool _scheduled;

        public MacSession(IntPtr device, string product)
        {
            _device = device;
            _product = product;
            _buffer = Marshal.AllocHGlobal(64);
            _callback = OnReport;
            _runLoop = CFRunLoopGetCurrent();
            _mode = MakeCFString("kCFRunLoopDefaultMode");
        }

        public bool Open()
        {
            var rc = IOHIDDeviceOpen(_device, 0);
            if (rc != 0)
            {
                if (_lastOpenRc == 0) { _lastOpenRc = rc; try { IOHIDRequestAccess(0); } catch { } }
                return false;
            }
            _opened = true;
            IOHIDDeviceRegisterInputReportCallback(_device, _buffer, 64, _callback, IntPtr.Zero);
            IOHIDDeviceScheduleWithRunLoop(_device, _runLoop, _mode);
            _scheduled = true;
            return true;
        }

        private void OnReport(IntPtr context, int result, IntPtr sender, uint type, uint reportID, IntPtr report, nint reportLength)
        {
            try
            {
                if (report == IntPtr.Zero || reportLength <= 0) return;
                var len = (int)Math.Min((long)reportLength, 64);
                var bytes = new byte[len];
                Marshal.Copy(report, bytes, 0, len);
                if (len == 0 || bytes[0] != (byte)reportID)
                {
                    var withId = new byte[len + 1];
                    withId[0] = (byte)reportID;
                    if (len > 0) Buffer.BlockCopy(bytes, 0, withId, 1, len);
                    bytes = withId;
                }
                _response = bytes;
            }
            catch { }
        }

        public int Send(byte featureIndex, byte function, byte[] args)
        {
            var report = new byte[20];
            report[0] = LongReport;
            report[1] = DirectDevice;
            report[2] = featureIndex;
            report[3] = (byte)((function << 4) | SoftwareId);
            for (var i = 0; i < args.Length && i < 16; i++) report[4 + i] = args[i];
            var ptr = Marshal.AllocHGlobal(report.Length);
            try
            {
                Marshal.Copy(report, 0, ptr, report.Length);
                return IOHIDDeviceSetReport(_device, OutputReportType, (nint)LongReport, ptr, report.Length);
            }
            finally { Marshal.FreeHGlobal(ptr); }
        }

        public byte[] Request(byte featureIndex, byte function, byte[] args, double timeoutSeconds = 1.5)
        {
            _response = null;
            var rc = Send(featureIndex, function, args);
            if (rc != 0) return null;
            var functionByte = (byte)((function << 4) | SoftwareId);
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                CFRunLoopRunInMode(_mode, 0.02, false);
                var r = _response;
                if (r == null) continue;
                if (r.Length < 7 || r[0] != LongReport) { _response = null; continue; }
                if (r[1] == DirectDevice && r[2] == 0xFF && r[3] == featureIndex) return null;
                if (r[1] == DirectDevice && r[2] == featureIndex && r[3] == functionByte) return r;
                _response = null;
            }
            return null;
        }

        public byte GetChangeHostFeature()
        {
            var root = Request(0x00, 0x00, new byte[] { 0x18, 0x14 });
            return root != null && root.Length > 4 ? root[4] : (byte)0;
        }

        public void Dispose()
        {
            try
            {
                if (_scheduled) IOHIDDeviceUnscheduleFromRunLoop(_device, _runLoop, _mode);
                if (_opened)
                {
                    IOHIDDeviceRegisterInputReportCallback(_device, _buffer, 64, null, IntPtr.Zero);
                    IOHIDDeviceClose(_device, 0);
                }
            }
            catch { }
            try { if (_mode != IntPtr.Zero) CFRelease(_mode); } catch { }
            try { Marshal.FreeHGlobal(_buffer); } catch { }
            try { CFRelease(_device); } catch { }
        }
    }
}
