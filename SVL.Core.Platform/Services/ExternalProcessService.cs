using SVL.Core.Platform.Abstractions;
using System.Diagnostics;
using System.Text;

namespace SVL.Core.Platform.Services;

public sealed class ExternalProcessService : IExternalProcessService, IProcessStartService
{
    private readonly Action<string, bool>? _smapiLog;

    private readonly Action<Process>? _onSmapiStarted;

    public ExternalProcessService(Action<string, bool>? smapiLog = null, Action<Process>? onSmapiStarted = null)
    {
        _smapiLog = smapiLog;
        _onSmapiStarted = onSmapiStarted;
    }

    public bool TryOpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryOpenPath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryLaunchProcess(string fileName, string arguments, string? workingDirectory = null)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                    ? Environment.CurrentDirectory
                    : workingDirectory
            });

            return true;
        }
        catch
        {
            return false;
        }
    }

    public Process? TryStartProcess(string fileName, string arguments, string? workingDirectory = null)
        => TryStartProcess(fileName, arguments, workingDirectory, null);

    public Process? TryStartProcess(string fileName, string arguments, string? workingDirectory, Action<string>? observeOutput)
    {
        var process = new Process();
        try
        {
            var name = Path.GetFileName(fileName);
            var smapi = name.Equals("StardewModdingAPI.exe", StringComparison.OrdinalIgnoreCase)
                || name.Equals("StardewModdingAPI", StringComparison.OrdinalIgnoreCase);
            process.StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = !smapi,
                CreateNoWindow = smapi,
                RedirectStandardInput = smapi,
                RedirectStandardOutput = smapi,
                RedirectStandardError = smapi,
                WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                    ? Environment.CurrentDirectory
                    : workingDirectory
            };
            if (smapi)
            {
                // SDL2 on Windows normally installs its own TSF UI-less sinks. Use the
                // native IME UI only for the SMAPI child, retaining explicit overrides.
                if (OperatingSystem.IsWindows())
                    process.StartInfo.Environment.TryAdd("SDL_IME_SHOW_UI", "1");

                // SMAPI's managed LogManager sets both Console streams to UTF-16LE.
                // A BOM here would become part of the first command. Native wrappers
                // without the managed payload retain the existing UTF-8 contract.
                Encoding encoding = File.Exists(Path.ChangeExtension(fileName, ".dll")) ||
                    File.Exists(Path.Combine(process.StartInfo.WorkingDirectory, "StardewModdingAPI.dll"))
                    ? new UnicodeEncoding(bigEndian: false, byteOrderMark: false)
                    : new UTF8Encoding(false);
                process.StartInfo.StandardInputEncoding = encoding;
                process.StartInfo.StandardOutputEncoding = encoding;
                process.StartInfo.StandardErrorEncoding = encoding;
                process.OutputDataReceived += (_, e) => Forward(e.Data, false);
                process.ErrorDataReceived += (_, e) => Forward(e.Data, true);
            }
            if (!process.Start())
            {
                process.Dispose();
                return null;
            }
            if (smapi)
            {
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                try { _onSmapiStarted?.Invoke(process); }
                catch (Exception e) { Forward("控制台输入未连接。" + e.Message, true); }
            }
            return process;
        }
        catch
        {
            process.Dispose();
            return null;
        }

        void Forward(string? line, bool error)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            if (!error && observeOutput != null)
            {
                try { observeOutput(line); }
                catch (Exception ex) { Debug.WriteLine(ex.GetType().Name); }
            }
            try { _smapiLog?.Invoke(line, error); }
            catch (Exception ex) { Debug.WriteLine(ex.Message); }
        }
    }

    public int RunCommand(string fileName, string arguments, string? workingDirectory = null)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                    ? Environment.CurrentDirectory
                    : workingDirectory
            }
        };

        process.Start();
        process.WaitForExit();
        return process.ExitCode;
    }
}
