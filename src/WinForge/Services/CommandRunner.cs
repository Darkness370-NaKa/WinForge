using System.Diagnostics;
using System.IO;
using System.Text;

namespace WinForge.Services;

public sealed record CommandResult(int ExitCode, string StandardOutput, string StandardError)
{
    public string CombinedOutput => string.Join(Environment.NewLine,
        new[] { StandardOutput, StandardError }.Where(x => !string.IsNullOrWhiteSpace(x)));

    public void EnsureSuccess(string operation)
    {
        if (ExitCode != 0)
            throw new InvalidOperationException(
                $"{operation} завершилась с кодом {ExitCode}.{Environment.NewLine}{CombinedOutput}");
    }
}

public sealed class CommandRunner
{
    public async Task<CommandResult> RunAsync(
        string executable,
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!process.Start())
                throw new InvalidOperationException($"Не удалось запустить процесс: {executable}");

            // Drain both streams without a cancellation token so a cancelled process cannot
            // deadlock because stdout/stderr buffers become full while it is being terminated.
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // The process exited between HasExited and Kill.
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    // Preserve cancellation as the primary outcome.
                }

                try
                {
                    await process.WaitForExitAsync(CancellationToken.None);
                }
                catch (InvalidOperationException)
                {
                    // The process has already exited.
                }

                await Task.WhenAll(stdoutTask, stderrTask);
                throw;
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            return new CommandResult(process.ExitCode, stdout, stderr);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException(
                $"Не удалось запустить {Path.GetFileName(executable)}. Проверьте, что инструмент установлен и доступен.", ex);
        }
    }
}
