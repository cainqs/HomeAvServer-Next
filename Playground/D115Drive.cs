using System.Net.WebSockets;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Playground;

/// <summary>
/// 交互式 CDP 工具：驱动 115 网盘 SPA 加点/输值/抓包，拿真实离线任务的 signed 请求。
/// 动作：
///   find   <regex>         列出叶子元素（tag + 可见文本 + 坐标）
///   click  <regex|#>       点击第一个匹配；"2" 表示第 2 个
///   fill   <regex>=<value> 给匹配到(占位符/名称/类名)的输入框填值并触发 input/change
///   capture <urlcontains> <sec>  抓取发往该子串的 POST + headers + postData
/// </summary>
public static class D115Drive
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    public static async Task RunAsync(string[] args)
    {
        var port = args.Length > 1 && int.TryParse(args[1], out var p) ? p : 9300;
        var action = args.Length > 2 ? args[2] : "find";
        var arg = args.Length > 3 ? args[3] : ".";

        using var ws = new ClientWebSocket();
        var page = await FindTarget(port);
        await ws.ConnectAsync(new Uri(page["webSocketDebuggerUrl"]!.ToString()), CancellationToken.None);
        Console.WriteLine("target: " + page["url"]?.ToString());

        switch (action)
        {
            case "find":
                var sanity = (await Eval(ws, "document.readyState + ' / ' + (document.body?document.body.textContent.length:-1)"))?.ToString();
                Console.WriteLine("SANITY: " + sanity);
                var fjs2 = $"(function(){{try{{var re=new RegExp({Jq(arg)},'i');var map={{}};document.querySelectorAll('*').forEach(function(e){{var t=(e.textContent||'').trim();if(e.children.length===0&&t&&t.length<60&&t.length>0){{if(!map[t])map[t]=[e.tagName,Math.round(e.getBoundingClientRect().x)+','+Math.round(e.getBoundingClientRect().y)];}}}});var out=[];Object.keys(map).forEach(function(k){{if(re.test(k))out.push(map[k][0]+':'+k+' @'+map[k][1]);}});return 'textlen='+document.body.textContent.length+'\\n'+out.slice(0,60).join('\\n');}}catch(err){{return'ERR '+err.message;}}}})()";
                Console.WriteLine("FIND: " + (await Eval(ws, fjs2))?.ToString());
                break;
            case "goto":
                await Send(ws, "Page.enable", new JObject(), 7777);
                await Send(ws, "Page.navigate", new JObject { ["url"] = arg }, 7778);
                await Task.Delay(3500);
                Console.WriteLine("GOTO -> " + arg + " ; textlen=" + (await Eval(ws, "document.body.textContent.length"))?["result"]?["value"]?.ToString());
                break;
            case "btns":
                var bjs = $"(function(){{try{{var re={Jq(arg)};if(re!==null)re=new RegExp(re,'i');var out=[];document.querySelectorAll('button,[role=button],[class*=btn],[class*=add],[class*=create],[class*=task],[class*=menu],[class*=item]').forEach(function(e){{var lab=(e.getAttribute&&(e.getAttribute('aria-label')||e.getAttribute('title')||e.getAttribute('placeholder')||''))||'';var t=(e.textContent||'').trim();var r=e.getBoundingClientRect();var label=t||lab;if(label&&label.length<40&&r.width>0&&(re===null||re.test(label))){{out.push((e.tagName+'['+(e.className||'').toString().slice(0,40)+']')+' '+label+' @'+Math.round(r.x+r.width/2)+','+Math.round(r.y+r.height/2));}}}});return out.slice(0,80).join('\\n')||'none';}}catch(err){{return'ERR '+err.message;}}}})()";
                Console.WriteLine("BTNS: " + (await Eval(ws, bjs))?["result"]?["value"]?.ToString());
                break;
            case "inputs":
                var ijs = $"(function(){{try{{var re={Jq(arg)};if(re!==null)re=new RegExp(re,'i');var out=[];document.querySelectorAll('textarea,input,[contenteditable=true],[contenteditable=\\\"\\\"]').forEach(function(e){{var ph=(e.getAttribute&&(e.getAttribute('placeholder')||e.getAttribute('aria-label')||e.getAttribute('name')||''))||'';var tag=e.tagName+(e.type?'['+e.type+']':'');if(!ph||ph.length<40){{if(re&&!re.test(ph))return;out.push(tag+' ph=\\\"'+ph+'\\\" @'+Math.round(e.getBoundingClientRect().x+e.getBoundingClientRect().width/2)+','+Math.round(e.getBoundingClientRect().y+e.getBoundingClientRect().height/2));}}}});return out.slice(0,60).join('\\n')||'no inputs';}}catch(err){{return'ERR '+err.message;}}}})()";
                Console.WriteLine("INPUTS: " + (await Eval(ws, ijs))?["result"]?["value"]?.ToString());
                break;
            case "click":
                // 形如 "625,90" 直接按坐标点
                if (arg.Trim().Contains(",") && arg.Trim().Split(',')[0].All(char.IsDigit) && arg.Trim().Split(',')[1].All(char.IsDigit))
                {
                    var parts = arg.Trim().Split(',');
                    int pxcx = int.Parse(parts[0]), pxcy = int.Parse(parts[1]);
                    var pr = new Random().Next(1000, 99999);
                    await Send(ws, "Input.dispatchMouseEvent", new JObject { ["type"] = "mouseMoved", ["x"] = pxcx, ["y"] = pxcy }, pr);
                    await Send(ws, "Input.dispatchMouseEvent", new JObject { ["type"] = "mousePressed", ["x"] = pxcx, ["y"] = pxcy, ["button"] = "left", ["clickCount"] = 1 }, pr + 1);
                    await Task.Delay(80);
                    await Send(ws, "Input.dispatchMouseEvent", new JObject { ["type"] = "mouseReleased", ["x"] = pxcx, ["y"] = pxcy, ["button"] = "left", ["clickCount"] = 1 }, pr + 2);
                    await Task.Delay(1200);
                    Console.WriteLine($"CLICK coord ({pxcx},{pxcy}); textlen=" + (await Eval(ws, "document.body.textContent.length"))?["result"]?["value"]?.ToString());
                    break;
                }
                var idx = arg.Trim().All(char.IsDigit) ? int.Parse(arg.Trim()) : 0;
                var re = arg.Trim().All(char.IsDigit) ? null : arg;
                var reJs = re != null ? Jq(re) : "null";
                var js = $"(function(){{try{{var re={reJs};if(re!==null)re=new RegExp(re,'i');var idx={idx};var els=Array.prototype.slice.call(document.querySelectorAll('*'));var hits=[];for(var k=0;k<els.length;k++){{var e=els[k];var t=(e.textContent||'').trim();if(e.children.length===0&&t&&t.length<50&&(re===null||re.test(t)))hits.push(e);}}var m=hits[Math.min(idx,hits.length-1)];if(!m)return'notfound';var r=m.getBoundingClientRect();return JSON.stringify({{cx:Math.round(r.x+r.width/2),cy:Math.round(r.y+r.height/2),clicked:(m.textContent||'').trim(),tag:m.tagName}});}}catch(err){{return'ERR '+err.message;}}}})()";
                var evalRaw = await Eval(ws, js);
                var cjs = evalRaw?["result"]?["value"]?.ToString();
                if (cjs == null && evalRaw?["exceptionDetails"] != null) Console.WriteLine("PICK-EXCEPTION: " + evalRaw["exceptionDetails"]);
                if (string.IsNullOrEmpty(cjs) || cjs.StartsWith("{")) {
                    Console.WriteLine("CLICK(pick): " + cjs);
                    var tag = cjs != null && cjs != "notfound" ? JObject.Parse(cjs) : null;
                    var before = (await Eval(ws, "document.body.textContent.length"))?["result"]?["value"]?.ToString();
                    if (tag != null) {
                        var cx = (int)tag["cx"]; var cy = (int)tag["cy"];
                        var rid = new Random().Next(1000, 99999);
                        await Send(ws, "Input.dispatchMouseEvent", new JObject { ["type"] = "mouseMoved", ["x"] = cx, ["y"] = cy }, rid);
                        await Task.Delay(250);
                        await Send(ws, "Input.dispatchMouseEvent", new JObject { ["type"] = "mousePressed", ["x"] = cx, ["y"] = cy, ["button"] = "left", ["clickCount"] = 1 }, rid + 1);
                        await Task.Delay(80);
                        await Send(ws, "Input.dispatchMouseEvent", new JObject { ["type"] = "mouseReleased", ["x"] = cx, ["y"] = cy, ["button"] = "left", ["clickCount"] = 1 }, rid + 2);
                    }
                    await Task.Delay(1500);
                    var after = (await Eval(ws, "document.body.textContent.length"))?["result"]?["value"]?.ToString();
                    Console.WriteLine($"CLICK done @({tag?["cx"]},{tag?["cy"]}) {tag?["clicked"]}; textlen {before}->{after}");
                } else {
                    Console.WriteLine("CLICK ERR: " + cjs);
                }
                break;
            case "fill":
                var i = arg.IndexOf('=');
                var sel = arg[..i]; var val = arg[(i + 1)..];
                var fjs = $"(function(){{try{{var re={Jq(sel)};re=new RegExp(re,'i');var a=Array.prototype.slice.call(document.querySelectorAll('textarea,input'));var t=a.find(function(e){{return re.test((e.placeholder||'')+' '+(e.name||'')+' '+(e.className||''));}});if(!t)t=a[0];if(!t)return'no input';var proto=t.tagName==='TEXTAREA'?window.HTMLTextAreaElement.prototype:window.HTMLInputElement.prototype;Object.getOwnPropertyDescriptor(proto,'value').set.call(t,{{V}});t.dispatchEvent(new Event('input',{{bubbles:true}}));t.dispatchEvent(new Event('change',{{bubbles:true}}));t.focus();return'filled '+(t.placeholder||t.name||t.tagName);}}catch(err){{return'ERR '+err.message;}}}})()".Replace("{V}", JsStr(val));
                Console.WriteLine((await Eval(ws, fjs))?["result"]?["value"]?.ToString() ?? "filled");
                await Task.Delay(300);
                break;
            case "hook":
                var hj = @"(function(){try{window.__captured=[];var O=XMLHttpRequest.prototype;
var add=function(o){if((o.u||'').indexOf('task')>=0||(o.u||'').indexOf('offline')>=0||(o.u||'').indexOf('clouddownload')>=0)window.__captured.push(o);};
var of=O.open;O.open=function(m,u){this.__m=m;this.__u=(typeof u==='string')?u:(u&&u.url||'');return of.apply(this,arguments);};
var ss=O.send;O.send=function(b){var self=this;self.__b=b;try{self.addEventListener('loadend',function(){if(self.__m){var bd=self.__b;var bodyTxt='';try{bodyTxt=(bd&&bd.toString)&&bd.toString();if(bd&&bd.get&&typeof bd.get==='function'){bodyTxt='URLSearchParams';}if(bd&&(bd instanceof FormData?true:false)){bodyTxt='FORM:';bd.forEach(function(v,k){bodyTxt+=k+'='+v+'&';});}if(typeof bd==='string')bodyTxt=bd.slice(0,4000);}catch(e){bodyTxt='ERR'+e.message;}add({u:self.__u,b:bodyTxt,rr:self.responseText?self.responseText.slice(0,800):'',s:self.status});}});}catch(e){}return ss.apply(this,arguments);};
var fs=window.fetch?window.fetch.bind(window):null;if(fs)window.fetch=function(){var a=arguments;var m=a[1]&&a[1].method||'GET';var p=fs.apply(null,arguments);if(m==='POST'){p.then(function(r){try{var bd=a[1]&&a[1].body;var bt='';try{if(typeof bd==='string')bt=bd.slice(0,4000);else if(bd&&(bd instanceof URLSearchParams))bt='USP:'+bd.toString().slice(0,4000);else if(bd&&(bd instanceof FormData)){bt='FORM:';bd.forEach(function(v,k){bt+=k+'='+v+'&';});}else bt=(typeof bd==='string')?bd:'<obj>';}catch(e){bt='ERR'+e.message;}add({u:(typeof a[0]==='string')?a[0]:(a[0]&&a[0].url||''),b:bt,rr:'',s:r.status});}catch(e){}});}return p;};
return 'hooked';}catch(err){return'ERR '+err.message;}})()";
                Console.WriteLine("HOOK: " + (await Eval(ws, hj))?["result"]?["value"]?.ToString());
                break;
            case "readnet":
                var rj = "JSON.stringify((window.__captured||[]).slice(-15))";
                Console.WriteLine("NET: " + (await Eval(ws, rj))?["result"]?["value"]?.ToString());
                break;
            case "scripts":
                var sj = @"performance.getEntriesByType('resource').map(r=>r.name).filter(u=>/\.js(\?|$)/.test(u)).join('\\n')";
                Console.WriteLine("SCRIPTS: " + (await Eval(ws, sj))?["result"]?["value"]?.ToString());
                break;
            case "nets":
                await Send(ws, "Network.enable", new JObject(), 40);
                var nbuf = new byte[1024 * 2048];
                var ndead = DateTime.UtcNow.AddSeconds(args.Length > 4 && int.TryParse(args[4], out var ns) ? ns : 10);
                Console.WriteLine($"all requests {ndead.Subtract(DateTime.UtcNow).TotalSeconds:0}s...");
                while (DateTime.UtcNow < ndead)
                {
                    using var nms = new MemoryStream();
                    WebSocketReceiveResult nres;
                    try { do { nres = await ws.ReceiveAsync(new ArraySegment<byte>(nbuf), CancellationToken.None); nms.Write(nbuf, 0, nres.Count); } while (!nres.EndOfMessage); }
                    catch { break; }
                    var nobj = JsonParse(Encoding.UTF8.GetString(nms.ToArray()));
                    if (nobj?["method"]?.ToString() != "Network.requestWillBeSent") continue;
                    var nreq = nobj["params"]?["request"];
                    var nurl = nreq?["url"]?.ToString() ?? "";
                    if ((nreq?["method"]?.ToString() ?? "") == "POST" || nurl.Contains("files") || nurl.Contains("offline") || nurl.Contains("task"))
                        Console.WriteLine($"{nreq?["method"]} {nurl}" + (nreq?["postData"]?.ToString() is string pd && pd.Length > 0 ? "\n  POSTDATA:" + (pd.Length > 2500 ? pd[..2500] + "..." : pd) : ""));
                }
                Console.WriteLine("\n=== nets done ===");
                break;
            case "capture":
                await Capture(ws, args[3], args.Length > 4 && int.TryParse(args[4], out var s) ? s : 15);
                break;
        }
    }

    private static string Jq(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'";
    private static string JsStr(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\n", "\\n") + "'";

    private static async Task Capture(ClientWebSocket ws, string urlSub, int seconds)
    {
        await Send(ws, "Network.enable", new JObject(), 40);
        var buffer = new byte[1024 * 2048];
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        Console.WriteLine($"capturing POSTs containing '{urlSub}' for {seconds}s...");
        while (DateTime.UtcNow < deadline)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult res;
            try { do { res = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None); ms.Write(buffer, 0, res.Count); } while (!res.EndOfMessage); }
            catch { break; }
            var obj = JsonParse(Encoding.UTF8.GetString(ms.ToArray()));
            if (obj?["method"]?.ToString() != "Network.requestWillBeSent") continue;
            var req = obj["params"]?["request"];
            var url = req?["url"]?.ToString() ?? "";
            if ((req?["method"]?.ToString() ?? "") == "POST" && url.Contains(urlSub))
            {
                Console.WriteLine($"\n### POST {url}");
                foreach (var kv in req?["headers"]?.ToObject<Dictionary<string, object?>>() ?? new()) Console.WriteLine($"   {kv.Key}: {kv.Value}");
                var pd = req?["postData"]?.ToString();
                if (!string.IsNullOrEmpty(pd)) Console.WriteLine($"  POSTDATA: {(pd.Length > 3000 ? pd[..3000] + "..." : pd)}");
            }
        }
        Console.WriteLine("\n=== done ===");
    }

    private static JObject? JsonParse(string s) { try { return JObject.Parse(s); } catch { return null; } }

    private static async Task<JObject?> Eval(ClientWebSocket ws, string expr)
    {
        return await Cdp(ws, "Runtime.evaluate", new JObject { ["expression"] = expr, ["returnByValue"] = true }, new Random().Next(1000, 99999));
    }

    private static async Task<JObject> FindTarget(int port)
    {
        for (var i = 0; i < 60; i++)
        {
            try { var arr = JArray.Parse(await Http.GetStringAsync($"http://127.0.0.1:{port}/json/list")); var p = (JObject?)(arr.FirstOrDefault(t => t["type"]?.ToString() == "page" && (t["url"]?.ToString() ?? "").Contains("wangpan")) ?? arr.FirstOrDefault(t => t["type"]?.ToString() == "page" && ((t["url"]?.ToString() ?? "").Contains("115.com") || (t["url"]?.ToString() ?? "").Contains("web.115.com")))); if (p != null) return p; }
            catch { }
            await Task.Delay(500);
        }
        throw new Exception("no page target");
    }

    private static async Task<JObject?> Cdp(ClientWebSocket ws, string method, JObject? parameters, int id)
    {
        await Send(ws, method, parameters, id);
        var buffer = new byte[1024 * 1024];
        while (true)
        {
            var obj = JsonParse(ReadFrame(ws, buffer));
            if (obj?["id"]?.Value<int>() == id) return obj["result"] as JObject;
        }
    }

    private static string ReadFrame(ClientWebSocket ws, byte[] buffer)
    {
        using var ms = new MemoryStream();
        WebSocketReceiveResult res;
        do { res = ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).GetAwaiter().GetResult(); ms.Write(buffer, 0, res.Count); } while (!res.EndOfMessage);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task Send(ClientWebSocket ws, string method, JObject? parameters, int id)
    {
        var msg = new JObject { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JObject() };
        await ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(msg.ToString())), WebSocketMessageType.Text, true, CancellationToken.None);
    }
}