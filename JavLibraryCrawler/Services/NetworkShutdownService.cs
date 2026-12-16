using Renci.SshNet;

namespace JavLibraryCrawler.Services;

public class NetworkShutdownService
{
    private readonly ILogger<NetworkShutdownService> _logger;

    public NetworkShutdownService(ILogger<NetworkShutdownService> logger)
    {
        _logger = logger;
    }

    public class ShutdownResult
    {
        public bool Success { get; set; }
        public string? Error { get; set; }
        public string? CommandOutput { get; set; }
    }

    public async Task<ShutdownResult> ShutdownAsync(string host, int port, string username,
        string? password, string os, bool force, bool reboot, int delayMinutes)
    {
        try
        {
            var command = BuildShutdownCommand(os, force, reboot, delayMinutes);

            using var client = new SshClient(host, port, username, password!);
            client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(10);

            await Task.Run(() => client.Connect());

            if (!client.IsConnected)
            {
                return new ShutdownResult { Success = false, Error = "SSH connection failed" };
            }

            using var cmd = client.CreateCommand(command);
            var output = await Task.Run(() => cmd.Execute());

            client.Disconnect();

            _logger.LogWarning("Shutdown executed on {Host}: {Command} -> {Output}", host, command, output);

            return new ShutdownResult { Success = true, CommandOutput = output };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to shutdown {Host}", host);
            return new ShutdownResult { Success = false, Error = ex.Message };
        }
    }

    private static string BuildShutdownCommand(string os, bool force, bool reboot, int delayMinutes)
    {
        var osLower = os.ToLowerInvariant();

        if (osLower == "windows")
        {
            var cmd = "shutdown";
            if (reboot)
                cmd += " /r";
            else
                cmd += " /s";
            if (force)
                cmd += " /f";
            if (delayMinutes > 0)
                cmd += $" /t {delayMinutes * 60}";
            else
                cmd += " /t 0";
            return cmd;
        }

        // linux / macos
        var unixCmd = "sudo shutdown";
        if (reboot)
            unixCmd += " -r";
        else
            unixCmd += " -h";
        if (force)
            unixCmd += " -f";
        if (delayMinutes > 0)
            unixCmd += $" +{delayMinutes}";
        else
            unixCmd += " now";
        return unixCmd;
    }
}