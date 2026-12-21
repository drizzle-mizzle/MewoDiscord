using System.Diagnostics;
using System.Text;

namespace MewoDiscord.Infrastructure;

internal static class ProcessRunner
{
    // Читаем stdout и stderr до EOF параллельно, чтобы запись дочернего процесса не блокировалась.
    private const int MaxCapturedChars = 8 * 1024 * 1024;

    private const int PipeDrainSeconds = 5;

    // TimedOut включает остановку по сигналу контроля диска.
    internal record ProcessResult(int ExitCode, string StandardOutput, string StandardError, bool TimedOut)
    {
        internal bool Ok => !TimedOut && ExitCode == 0;
    }

    internal static async Task<ProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        string? workingDirectory = null,
        Func<CancellationToken, Task>? watchdog = null,
        byte[]? standardInput = null)
    {
        using var process = Start(fileName, arguments, workingDirectory, standardInput != null);

        var stdout = ReadAsync(process.StandardOutput);
        var stderr = ReadAsync(process.StandardError);

        using var stop = new CancellationTokenSource(timeout);
        var guard = watchdog == null ? Task.CompletedTask : GuardAsync(watchdog, stop);
        var input = standardInput == null ? Task.CompletedTask : WriteAsync(process, standardInput, stop.Token);
        var timedOut = false;

        try
        {
            await process.WaitForExitAsync(stop.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            Kill(process);
        }

        await stop.CancelAsync();
        await guard;
        await input;

        var output = await DrainAsync(stdout);
        var error = await DrainAsync(stderr);

        return new ProcessResult(timedOut ? -1 : process.ExitCode, output, error, timedOut);
    }

    #region Internals

    private static Process Start(string fileName, IReadOnlyList<string> arguments, string? workingDirectory, bool redirectInput)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardInput = redirectInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,

            // Классификатор yt-dlp ожидает UTF-8 независимо от кодировки консоли.
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (workingDirectory != null)
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return Process.Start(startInfo) ?? throw new InvalidOperationException($"не удалось запустить {fileName}");
    }

    private static async Task WriteAsync(Process process, byte[] input, CancellationToken token)
    {
        try
        {
            await using var stream = process.StandardInput.BaseStream;
            await stream.WriteAsync(input, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
            // Процесс может завершиться до чтения всего ввода.
        }
    }

    private static async Task<string> ReadAsync(StreamReader reader)
    {
        var builder = new StringBuilder();
        var buffer = new char[8192];
        int read;

        while ((read = await reader.ReadAsync(buffer)) > 0)
        {
            if (builder.Length < MaxCapturedChars)
            {
                builder.Append(buffer, 0, Math.Min(read, MaxCapturedChars - builder.Length));
            }
        }

        return builder.ToString();
    }

    private static async Task<string> DrainAsync(Task<string> reading)
    {
        try
        {
            return await reading.WaitAsync(TimeSpan.FromSeconds(PipeDrainSeconds));
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось дочитать вывод процесса: {Message}", ex.Message);
            return string.Empty;
        }
    }

    // Завершение проверки без отмены означает, что процесс нужно остановить.
    private static async Task GuardAsync(Func<CancellationToken, Task> watchdog, CancellationTokenSource stop)
    {
        try
        {
            await watchdog(stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Контроль операции прерван, процесс будет остановлен: {Type}", ex.GetType().Name);
        }

        await stop.CancelAsync();
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(TimeSpan.FromSeconds(PipeDrainSeconds));
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось убить зависший процесс: {Message}", ex.Message);
        }
    }

    #endregion
}
