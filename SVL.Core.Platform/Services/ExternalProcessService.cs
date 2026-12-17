using SVL.Core.Platform.Abstractions;
using System.Diagnostics;

namespace SVL.Core.Platform.Services;

public sealed class ExternalProcessService : IExternalProcessService, IProcessStartService
{
    private readonly Func<string, bool>? _openWebUrl;

    public ExternalProcessService(Func<string, bool>? openWebUrl = null) => _openWebUrl = openWebUrl;

    public bool TryOpenUrl(string url)
    {
        if (_openWebUrl is not null) return _openWebUrl(url);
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
        if (_openWebUrl is not null && Uri.TryCreate(path, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https") return _openWebUrl(path);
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
    {
        try
        {
            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    UseShellExecute = true,
                    WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                        ? Environment.CurrentDirectory
                        : workingDirectory
                }
            };

            return process.Start() ? process : null;
        }
        catch
        {
            return null;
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
