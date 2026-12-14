using System.Diagnostics;
using PixelBackup.Core.Adb;
using Xunit;

namespace PixelBackup.Tests;

/// <summary>
/// Der Wächter um die äußeren Aufrufe. Geprüft wird mit gewöhnlichen
/// Shell-Prozessen statt mit adb: Hängen, Schweigen und Weiterarbeiten lassen
/// sich so ohne Gerät und vor allem <em>verlässlich</em> nachstellen.
/// </summary>
public class ProcessRunnerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Diese Prüfungen brauchen eine POSIX-Shell.</summary>
    private static bool HasShell => !OperatingSystem.IsWindows() && File.Exists("/bin/sh");

    private static Task<ProcessResult> ShAsync(
        string script,
        ProcessLimits? limits = null,
        CancellationToken ct = default,
        Action<string>? onOutputLine = null) =>
        ProcessRunner.RunAsync("/bin/sh", new[] { "-c", script }, ct, onOutputLine, null, limits);

    // ------------------------------------------------------------ Normalfall

    [Fact]
    public async Task AnOrdinaryCallReturnsItsOutput()
    {
        if (!HasShell)
        {
            return;
        }

        var result = await ShAsync("echo hallo; echo fehler 1>&2", ProcessLimits.After(TimeSpan.FromSeconds(20)), Ct);

        Assert.True(result.Success);
        Assert.Equal("hallo", result.OutputLines.Single());
        Assert.Contains("fehler", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheExitCodeIsPassedOn()
    {
        if (!HasShell)
        {
            return;
        }

        var result = await ShAsync("exit 7", ProcessLimits.After(TimeSpan.FromSeconds(20)), Ct);

        Assert.False(result.Success);
        Assert.Equal(7, result.ExitCode);
    }

    // ------------------------------------------------------- Gesamtzeitgrenze

    [Fact]
    public async Task AHangingCallIsStoppedAfterTheTotalTime()
    {
        if (!HasShell)
        {
            return;
        }

        var clock = Stopwatch.StartNew();

        var error = await Assert.ThrowsAsync<AdbTimeoutException>(
            () => ShAsync("sleep 60", ProcessLimits.After(TimeSpan.FromSeconds(1)), Ct));

        clock.Stop();

        Assert.Equal(ProcessTimeout.Total, error.Reason);

        // Nicht erst nach den 60 Sekunden des Prozesses.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"Hat {clock.Elapsed} gebraucht.");
    }

    [Fact]
    public async Task WithoutALimitNothingIsStopped()
    {
        if (!HasShell)
        {
            return;
        }

        var result = await ShAsync("sleep 1; echo fertig", ProcessLimits.None, Ct);

        Assert.True(result.Success);
        Assert.Equal("fertig", result.OutputLines.Single());
    }

    // ---------------------------------------------------------- Stille-Grenze

    [Fact]
    public async Task SilenceEndsTheCall()
    {
        if (!HasShell)
        {
            return;
        }

        var error = await Assert.ThrowsAsync<AdbTimeoutException>(
            () => ShAsync("echo start; sleep 60", ProcessLimits.Idle(TimeSpan.FromSeconds(2)), Ct));

        Assert.Equal(ProcessTimeout.Idle, error.Reason);
        Assert.Contains("Lebenszeichen", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Der wichtigste Fall: Ein Vorgang, der lange dauert, aber meldet, dass er
    /// arbeitet, darf nicht abgewürgt werden. Genau das würde eine
    /// Gesamtzeitgrenze tun.
    /// </summary>
    [Fact]
    public async Task AChattyCallSurvivesFarBeyondTheIdleLimit()
    {
        if (!HasShell)
        {
            return;
        }

        var lines = 0;

        var result = await ShAsync(
            "i=0; while [ $i -lt 12 ]; do echo zeile $i; sleep 0.25; i=$((i+1)); done",
            ProcessLimits.Idle(TimeSpan.FromSeconds(1)),
            Ct,
            _ => Interlocked.Increment(ref lines));

        Assert.True(result.Success);
        Assert.Equal(12, lines);
    }

    /// <summary>
    /// Und der Fall, für den es den Zähler gibt: Das Werkzeug schweigt, arbeitet
    /// aber – zu sehen allein an der wachsenden Zieldatei.
    /// </summary>
    [Fact]
    public async Task AGrowingFileCountsAsASignOfLife()
    {
        if (!HasShell)
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("pixelbackup-wachhund-");
        var target = Path.Combine(directory.FullName, "daten.bin");

        try
        {
            // Schreibt still vor sich hin: keine einzige Ausgabezeile.
            var script = $"i=0; while [ $i -lt 12 ]; do echo -n xxxxxxxxxx >> '{target}'; sleep 0.25; i=$((i+1)); done";

            var result = await ShAsync(
                script,
                ProcessLimits.Idle(TimeSpan.FromSeconds(1), ProcessLimits.BytesAt(target)),
                Ct);

            Assert.True(result.Success);
            Assert.True(new FileInfo(target).Length > 0);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WithoutTheCounterTheSameSilentCallIsStopped()
    {
        if (!HasShell)
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("pixelbackup-wachhund-");
        var target = Path.Combine(directory.FullName, "daten.bin");

        try
        {
            var script = $"i=0; while [ $i -lt 12 ]; do echo -n xxxxxxxxxx >> '{target}'; sleep 0.25; i=$((i+1)); done";

            var error = await Assert.ThrowsAsync<AdbTimeoutException>(
                () => ShAsync(script, ProcessLimits.Idle(TimeSpan.FromSeconds(1)), Ct));

            Assert.Equal(ProcessTimeout.Idle, error.Reason);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // ----------------------------------------------------------- Abbruch

    [Fact]
    public async Task TheUsersCancellationStaysACancellation()
    {
        if (!HasShell)
        {
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));

        // Kein Zeitlimit-Fehler, sondern der übliche Abbruch.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ShAsync("sleep 60", ProcessLimits.After(TimeSpan.FromMinutes(5)), cts.Token));
    }

    [Fact]
    public async Task ACancelledCallLeavesNoProcessBehind()
    {
        if (!HasShell)
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("pixelbackup-wachhund-");
        var marker = Path.Combine(directory.FullName, "lebt");

        try
        {
            // Der Enkelprozess schriebe die Marke erst nach zwei Sekunden.
            var script = $"(sleep 2; touch '{marker}') & sleep 60";

            await Assert.ThrowsAsync<AdbTimeoutException>(
                () => ShAsync(script, ProcessLimits.After(TimeSpan.FromMilliseconds(600)), Ct));

            await Task.Delay(TimeSpan.FromSeconds(3), Ct);

            Assert.False(File.Exists(marker), "Der Enkelprozess hat den Abschuss überlebt.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // ------------------------------------------------------- Ausgabe in Datei

    [Fact]
    public async Task OutputGoesToTheFileByteForByte()
    {
        if (!HasShell)
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("pixelbackup-wachhund-");
        var target = Path.Combine(directory.FullName, "strom.bin");

        try
        {
            var result = await ProcessRunner.RunToFileAsync(
                "/bin/sh",
                new[] { "-c", "printf 'abc'" },
                target,
                Ct,
                ProcessLimits.After(TimeSpan.FromSeconds(20)));

            Assert.True(result.Success);
            Assert.Equal(new byte[] { 0x61, 0x62, 0x63 }, await File.ReadAllBytesAsync(target, Ct));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AStalledStreamIsStoppedToo()
    {
        if (!HasShell)
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("pixelbackup-wachhund-");
        var target = Path.Combine(directory.FullName, "strom.bin");

        try
        {
            var error = await Assert.ThrowsAsync<AdbTimeoutException>(
                () => ProcessRunner.RunToFileAsync(
                    "/bin/sh",
                    new[] { "-c", "printf 'abc'; sleep 60" },
                    target,
                    Ct,
                    ProcessLimits.Idle(TimeSpan.FromSeconds(2))));

            Assert.Equal(ProcessTimeout.Idle, error.Reason);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // ----------------------------------------------------------- Kurzaufruf

    [Fact]
    public void TheQuickCallGivesUpInsteadOfHanging()
    {
        if (!HasShell)
        {
            return;
        }

        var clock = Stopwatch.StartNew();
        var ok = ProcessRunner.TryRunQuick("/bin/sh", "-c 'sleep 60'", out _, timeoutMs: 700);
        clock.Stop();

        Assert.False(ok);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"Hat {clock.Elapsed} gebraucht.");
    }

    // ---------------------------------------------------------------------
    // Einordnung der typischen adb-Aussetzer. Das ist der zweite Teil der
    // Härtung: erkennen, was sich von selbst beheben lässt.
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("adb server version (39) doesn't match this client (41); killing...")]
    [InlineData("* cannot connect to daemon at tcp:5037: Connection refused")]
    [InlineData("error: failed to start daemon")]
    [InlineData("adb server is out of date.  killing...")]
    public void ADeadDaemonIsRecognisedAsSuch(string text)
    {
        var result = new ProcessResult(1, string.Empty, text);
        Assert.Equal(AdbFault.ServerGone, AdbClient.ClassifyFault(result));
    }

    [Theory]
    [InlineData("error: device offline")]
    [InlineData("error: device still authorizing")]
    [InlineData("adb: error: protocol fault (couldn't read status): Success")]
    [InlineData("error: transport endpoint is not connected")]
    [InlineData("adb: error: connection reset by peer")]
    public void ATransportHiccupIsRecognisedAsSuch(string text)
    {
        var result = new ProcessResult(1, string.Empty, text);
        Assert.Equal(AdbFault.Transient, AdbClient.ClassifyFault(result));
    }

    [Fact]
    public void AnOrdinaryFailureIsNotRetried()
    {
        // Kein Transportfehler, sondern eine echte Absage des Geräts: Ein
        // zweiter Versuch würde nur dieselbe Antwort bringen.
        var result = new ProcessResult(1, string.Empty, "adb: error: remote object '/sdcard/weg.txt' does not exist");
        Assert.Equal(AdbFault.None, AdbClient.ClassifyFault(result));
    }

    [Fact]
    public void AGoodResultIsNeverAFault()
    {
        // Auch dann nicht, wenn in der Ausgabe zufällig "device offline" steht.
        var result = new ProcessResult(0, "device offline", string.Empty);
        Assert.Equal(AdbFault.None, AdbClient.ClassifyFault(result));
    }
}
