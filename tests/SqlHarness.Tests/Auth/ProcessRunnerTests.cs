using System.Diagnostics;

using SqlHarness.Core.Auth;
using SqlHarness.Tests;

namespace SqlHarness.Tests.Auth;

[Collection(ResourceSensitiveCollection.Name)]
public sealed class ProcessRunnerTests
{
    // Allow up to 60 s for a cold PowerShell process on a shared CI runner. The
    // cancellation assertions begin only after both live PIDs are published;
    // publisher-side failures still surface immediately via the ERROR marker.
    private const int PidPublicationWaitAttempts = 2400;
    private const int PidPublicationWaitDelayMs = 25;
    private const int DirectoryDeleteRetryAttempts = 10;
    private const int DirectoryDeleteRetryDelayMs = 100;

    // Publisher arguments: pid file, child script and child stderr file.
    // The child -File path is embedded in quotes because Windows PowerShell 5.1
    // Start-Process joins -ArgumentList without quoting, which silently breaks on
    // temp paths containing spaces (child dies on arrival, tree assertions vacuous).
    // The append retry matters too: the test polls the pid file while the publisher
    // appends, and a share-read open would otherwise fail Add-Content, leaving exactly
    // one published line and a bare publication timeout.
    private const string ParentScriptTemplate = """
        $ErrorActionPreference = 'Stop'
        try {
            Set-Content -LiteralPath $args[0] -Value $PID
            $child = Start-Process -FilePath powershell.exe -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"' + $args[1] + '"')) -PassThru -WindowStyle Hidden -RedirectStandardError $args[2]
            $published = $false
            for ($i = 0; $i -lt 50 -and -not $published; $i++) {
                try { Add-Content -LiteralPath $args[0] -Value $child.Id -ErrorAction Stop; $published = $true }
                catch { if ($_.Exception -isnot [System.IO.IOException]) { throw }; Start-Sleep -Milliseconds 100 }
            }
            if (-not $published) { throw 'Child process id could not be published.' }
            while ($true) { Start-Sleep -Seconds 1 }
        } catch {
            $publisherError = $_
            $errorLine = 'ERROR: ' + $publisherError.Exception.Message
            $errorPublished = $false
            for ($i = 0; $i -lt 50 -and -not $errorPublished; $i++) {
                try { Add-Content -LiteralPath $args[0] -Value $errorLine -ErrorAction Stop; $errorPublished = $true }
                catch {
                    $markerWriteError = $_.Exception
                    if ($markerWriteError -isnot [System.IO.IOException]) {
                        $failureMessage = 'Could not publish the original publisher error marker. Original publisher error: ' + $publisherError.Exception.Message + '. Marker write failure (' + $markerWriteError.GetType().FullName + '): ' + $markerWriteError.Message
                        $failures = [System.Exception[]]@($publisherError.Exception, $markerWriteError)
                        throw [System.AggregateException]::new($failureMessage, $failures)
                    }
                    Start-Sleep -Milliseconds 100
                }
            }
            if (-not $errorPublished) { throw ('Could not publish the original publisher error: ' + $publisherError.Exception.Message) }
            throw $publisherError
        }
        """;

    [Fact]
    public void ProcessAbstractions_AreInternal()
    {
        Assert.False(typeof(ProcessResult).IsPublic);
        Assert.False(typeof(IProcessRunner).IsPublic);
        Assert.False(typeof(ProcessRunner).IsPublic);
    }

    [WindowsFact]
    public async Task RunAsync_ClosesChildStandardInput()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runner = new ProcessRunner();
        var result = await runner.RunAsync(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            ["/c", "set /p x= & echo done"],
            workingDirectory: Environment.SystemDirectory,
            cancellationToken: timeout.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("done", result.StandardOutput, StringComparison.OrdinalIgnoreCase);
    }

    [WindowsFact]
    public async Task RunAsync_CancellationTerminatesEntireProcessTree()
    {
        // The space in the directory name is deliberate: it pins the quoting fix.
        var testDirectory = Path.Combine(Path.GetTempPath(), $"sqlharness test-{Guid.NewGuid():N}");
        var pidFile = Path.Combine(testDirectory, "processes.pid");
        var childScript = Path.Combine(testDirectory, "child.ps1");
        var parentScript = Path.Combine(testDirectory, "parent.ps1");
        var childStandardError = Path.Combine(testDirectory, "child.stderr.log");
        Directory.CreateDirectory(testDirectory);
        await File.WriteAllTextAsync(childScript, "while ($true) { Start-Sleep -Seconds 1 }");
        await File.WriteAllTextAsync(parentScript, ParentScriptTemplate);
        using var cancellation = new CancellationTokenSource();
        var runner = new ProcessRunner();
        int[] processIds = [];
        Task<ProcessResult>? run = null;

        try
        {
            run = runner.RunAsync(
                "powershell.exe",
                ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", parentScript, pidFile, childScript, childStandardError],
                cancellationToken: cancellation.Token);
            processIds = await WaitForPidsAsync(pidFile, childStandardError, run);

            foreach (var pid in processIds)
            {
                Assert.True(
                    IsProcessAlive(pid),
                    $"Published process {pid} was already dead; tree-termination assertion would be vacuous.");
            }

            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            foreach (var pid in processIds)
            {
                Assert.True(
                    await WaitForExitAsync(pid),
                    $"Canceled process {pid} remained alive.");
            }
        }
        finally
        {
            await CleanupTreeAsync(run, cancellation, processIds, pidFile, testDirectory);
        }
    }

    private static async Task CleanupTreeAsync(
        Task<ProcessResult>? run,
        CancellationTokenSource cancellation,
        int[] knownProcessIds,
        string pidFile,
        string testDirectory)
    {
        cancellation.Cancel();
        if (run is not null)
        {
            try
            {
                await run.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }
        }

        var processIds = knownProcessIds
            .Concat(await ReadPublishedPidsAsync(pidFile))
            .Distinct()
            .ToArray();
        foreach (var pid in processIds)
            await KillAndWaitForExitAsync(pid);

        if (Directory.Exists(testDirectory))
            await DeleteDirectoryWithRetryAsync(testDirectory);
    }

    private static async Task DeleteDirectoryWithRetryAsync(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (IOException) when (attempt < DirectoryDeleteRetryAttempts - 1)
            {
                await Task.Delay(DirectoryDeleteRetryDelayMs);
            }
        }
    }

    private static Task<int[]> ReadPublishedPidsAsync(string path) =>
        Task.FromResult(
            (TryReadPidLines(path) ?? [])
            .Select(line => int.TryParse(line, out var pid) ? pid : 0)
            .Where(pid => pid > 0)
            .ToArray());

    private static async Task<int[]> WaitForPidsAsync(
        string path,
        string childStandardErrorPath,
        Task<ProcessResult> run)
    {
        for (var attempt = 0; attempt < PidPublicationWaitAttempts; attempt++)
        {
            var lines = TryReadPidLines(path);
            if (lines is not null)
            {
                if (lines.Length == 2 && lines.All(line => int.TryParse(line, out _)))
                    return lines.Select(int.Parse).ToArray();

                if (lines.Any(line => line.StartsWith("ERROR", StringComparison.Ordinal)))
                    throw new InvalidOperationException(
                        "Process tree publisher reported an error." + Environment.NewLine +
                        DescribePidFileLines(lines) + Environment.NewLine +
                        DescribeRunTask(run) + Environment.NewLine +
                        DescribeChildStandardError(childStandardErrorPath));
            }

            await Task.Delay(PidPublicationWaitDelayMs);
        }

        throw new TimeoutException(
            $"Process tree did not publish both process ids after {PidPublicationWaitAttempts} attempts." +
            Environment.NewLine +
            DescribePidFile(path) + Environment.NewLine +
            DescribeRunTask(run) + Environment.NewLine +
            DescribeChildStandardError(childStandardErrorPath));
    }

    // Share-tolerant read: FileShare.ReadWrite so polling never denies the publisher's
    // append (a share-read open races Add-Content and silently drops the second line).
    // Returns null when the file is missing or momentarily locked exclusively.
    private static string[]? TryReadPidLines(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var lines = reader.ReadToEnd().Split(["\r\n", "\n"], StringSplitOptions.None);
            return lines is [.., ""] ? lines[..^1] : lines;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string DescribePidFile(string path)
    {
        if (!File.Exists(path))
            return $"Pid file: not created at {path}.";

        var lines = TryReadPidLines(path);
        return lines is null
            ? $"Pid file: unreadable at {path} (locked or inaccessible)."
            : DescribePidFileLines(lines);
    }

    private static string DescribePidFileLines(string[] lines)
    {
        const int maxPreviewChars = 512;
        var preview = string.Join(" | ", lines.Take(8));
        if (preview.Length > maxPreviewChars)
            preview = preview[..maxPreviewChars] + "…";
        return $"Pid file: {lines.Length} line(s): {preview}.";
    }

    private static string DescribeRunTask(Task<ProcessResult>? run)
    {
        if (run is null)
            return "Publisher task: unknown (not provided).";
        if (run.IsCompletedSuccessfully)
            return $"Publisher task: {run.Status} (exit code {run.Result.ExitCode}).";
        if (run.IsFaulted)
            return $"Publisher task: Faulted ({run.Exception?.GetBaseException().Message}).";
        if (run.IsCanceled)
            return "Publisher task: Canceled.";
        return $"Publisher task: {run.Status} (still running).";
    }

    private static string DescribeChildStandardError(string? childStandardErrorPath)
    {
        if (childStandardErrorPath is null)
            return "Child stderr: no capture file configured.";
        try
        {
            if (!File.Exists(childStandardErrorPath))
                return $"Child stderr: file was not created at {childStandardErrorPath}.";

            const int maxTailChars = 4096;
            var content = File.ReadAllText(childStandardErrorPath);
            if (content.Length > maxTailChars)
                return $"Child stderr tail (truncated to {maxTailChars} chars): {content[^maxTailChars..]}";
            return $"Child stderr: {content}";
        }
        catch (Exception exception)
        {
            return $"Child stderr: unreadable at {childStandardErrorPath} ({exception.GetType().Name}: {exception.Message}).";
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitForExitAsync(int pid)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited)
                    return true;
            }
            catch (ArgumentException)
            {
                return true;
            }

            await Task.Delay(25);
        }

        return false;
    }

    private static async Task KillAndWaitForExitAsync(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // The process exited after HasExited was checked.
                }
            }

            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (ArgumentException)
        {
            // The process exited before its handle could be opened.
        }
    }
}