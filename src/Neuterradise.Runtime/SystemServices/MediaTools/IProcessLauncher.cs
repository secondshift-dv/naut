using System.Diagnostics;
using System.IO;
using System.Text;

namespace Neuterradise.App.SystemServices.MediaTools;

public interface IProcessLauncher
{

    Task<ProcessRunResult> RunAsync(ProcessRunRequest request, CancellationToken cancellationToken = default);
}

public sealed record ProcessRunRequest(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    TimeSpan? Timeout = null,
    int MaxCapturedCharacters = BoundedProcessLauncher.DefaultMaxCapturedCharacters,
    Func<string, Task>? OutputLineReceived = null);

public sealed record ProcessRunResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut);

public sealed class BoundedProcessLauncher : IProcessLauncher
{
    public const int DefaultMaxCapturedCharacters = 1024 * 1024;
    public const int MaximumMaxCapturedCharacters = 8 * 1024 * 1024;
    public static TimeSpan DefaultTimeout { get; } = TimeSpan.FromMinutes(5);

    private readonly TimeSpan _defaultTimeout;

    public BoundedProcessLauncher(TimeSpan? defaultTimeout = null)
    {
        _defaultTimeout = defaultTimeout ?? DefaultTimeout;
        if (_defaultTimeout <= TimeSpan.Zero || _defaultTimeout > TimeSpan.FromDays(1))
        {
            throw new ArgumentOutOfRangeException(
                nameof(defaultTimeout),
                "The default process timeout must be positive and no longer than one day.");
        }
    }

    public async Task<ProcessRunResult> RunAsync(
        ProcessRunRequest request,
        CancellationToken cancellationToken = default)
    {
        Validate(request);
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = new CancellationTokenSource(request.Timeout ?? _defaultTimeout);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token);

        using var process = StartProcess(request);

        var outputTask = ReadBoundedAsync(
            process.StandardOutput,
            request.MaxCapturedCharacters, request.OutputLineReceived);
        var errorTask = ReadBoundedAsync(
            process.StandardError,
            request.MaxCapturedCharacters);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested)
        {
            timedOut = timeout.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested;
            TryKill(process);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);

            if (!timedOut)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
        }

        var standardOutput = await outputTask.ConfigureAwait(false);
        var standardError = await errorTask.ConfigureAwait(false);
        return new ProcessRunResult(
            process.ExitCode,
            standardOutput,
            standardError,
            timedOut);
    }

    private static Process StartProcess(ProcessRunRequest request)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = request.ExecutablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        if (request.WorkingDirectory is not null)
        {
            startInfo.WorkingDirectory = request.WorkingDirectory;
        }

        foreach (var argument in request.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The approved external media tool did not start.");
        TrySetBelowNormalPriority(process);
        return process;

    }

    public async Task<byte[]?> RunBinaryAsync(ProcessRunRequest request, int maxBytes, CancellationToken cancellationToken = default)
    {
        Validate(request);
        if (maxBytes <= 0 || maxBytes > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = new CancellationTokenSource(request.Timeout ?? _defaultTimeout);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        using var process = StartProcess(request);
        var output = ReadBinaryBoundedAsync(process.StandardOutput.BaseStream, maxBytes);
        var error = ReadBoundedAsync(process.StandardError, request.MaxCapturedCharacters);
        try
        {
            await process.WaitForExitAsync(bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested)
        {
            TryKill(process);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await output.ConfigureAwait(false);
            await error.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        var bytes = await output.ConfigureAwait(false);
        await error.ConfigureAwait(false);
        return process.ExitCode == 0 ? bytes : null;
    }

    private static async Task<byte[]?> ReadBinaryBoundedAsync(Stream stream, int maxBytes)
    {
        using var output = new MemoryStream(maxBytes);
        var buffer = new byte[8192];
        var overflow = false;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            if (overflow || output.Length + read > maxBytes) overflow = true;
            else output.Write(buffer, 0, read);
        }
        return overflow ? null : output.ToArray();
    }

    private static void Validate(ProcessRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ExecutablePath);
        ArgumentNullException.ThrowIfNull(request.Arguments);

        if (!Path.IsPathFullyQualified(request.ExecutablePath))
        {
            throw new ArgumentException(
                "An approved external tool path must be fully qualified.",
                nameof(request));
        }

        if (request.WorkingDirectory is not null
            && !Path.IsPathFullyQualified(request.WorkingDirectory))
        {
            throw new ArgumentException("The working directory must be fully qualified.", nameof(request));
        }

        if (request.Timeout is { } timeout
            && (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromDays(1)))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "The process timeout must be positive and no longer than one day.");
        }

        if (request.MaxCapturedCharacters < 1
            || request.MaxCapturedCharacters > MaximumMaxCapturedCharacters)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                $"Captured output must be between 1 and {MaximumMaxCapturedCharacters} characters per stream.");
        }

        if (request.Arguments.Any(static argument => argument is null))
        {
            throw new ArgumentException("Process arguments cannot contain null values.", nameof(request));
        }
    }

    private static async Task<string> ReadBoundedAsync(
        StreamReader reader,
        int maxCapturedCharacters, Func<string, Task>? lineReceived = null)
    {
        if (lineReceived is not null)
        {
            var text = new StringBuilder();
            var line = new StringBuilder();
            var chars = new char[4096];
            int count;
            while ((count = await reader.ReadAsync(chars.AsMemory()).ConfigureAwait(false)) > 0)
            {
                for (var index = 0; index < count; index++)
                {
                    var value = chars[index];
                    if (text.Length < maxCapturedCharacters) text.Append(value);
                    if (value == '\n')
                    {
                        await lineReceived(line.ToString().TrimEnd('\r')).ConfigureAwait(false);
                        line.Clear();
                    }
                    else if (line.Length < 4096) line.Append(value);
                }
            }
            return text.ToString();
        }
        var buffer = new char[4096];
        var captured = new StringBuilder(Math.Min(maxCapturedCharacters, buffer.Length));
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            var remaining = maxCapturedCharacters - captured.Length;
            if (remaining > 0)
            {
                captured.Append(buffer, 0, Math.Min(read, remaining));
            }
        }

        return captured.ToString();
    }

    private static void TrySetBelowNormalPriority(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (InvalidOperationException) { }
        catch (NotSupportedException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (NotSupportedException)
        {
        }
    }
}
