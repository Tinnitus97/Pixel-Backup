using System.Diagnostics;
using System.Text;

using PixelBackup.Core.Localization;

namespace PixelBackup.Core.Adb;

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Success => ExitCode == 0;

    public IEnumerable<string> OutputLines =>
        StandardOutput.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0);

    public string CombinedOutput =>
        string.IsNullOrWhiteSpace(StandardError) ? StandardOutput : StandardOutput + Environment.NewLine + StandardError;

    /// <summary>Kurze, für die Oberfläche geeignete Fehlerbeschreibung.</summary>
    public string ErrorSummary
    {
        get
        {
            var text = string.IsNullOrWhiteSpace(StandardError) ? StandardOutput : StandardError;
            var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
            return string.IsNullOrEmpty(line) ? Loc.Tr($"Exit-Code {ExitCode}", $"exit code {ExitCode}") : line;
        }
    }
}

/// <summary>Woran ein Aufruf gescheitert ist, wenn er nicht von selbst endete.</summary>
public enum ProcessTimeout
{
    /// <summary>Gar nicht – der Prozess ist von selbst fertig geworden.</summary>
    None,

    /// <summary>Die Gesamtzeit war aufgebraucht.</summary>
    Total,

    /// <summary>Kein Lebenszeichen mehr: keine Ausgabe, kein Fortschritt.</summary>
    Idle
}

/// <summary>
/// Zeitgrenzen für einen äußeren Aufruf.
///
/// Dahinter steht eine Erfahrung, die jedes Werkzeug mit USB-Geräten macht: Ein
/// blockierender Aufruf im Treiber hat kein eigenes Zeitlimit und kann endlos
/// stehenbleiben. Ein Zeitlimit muss deshalb von außen kommen – von uns.
///
/// <see cref="Timeout"/> ist die Gesamtgrenze und passt für kurze Auskünfte.
/// Für Übertragungen taugt sie nicht: Ein Sicherungslauf darf Stunden dauern.
/// Dort zählt <see cref="IdleTimeout"/> – die Zeit <em>ohne Lebenszeichen</em>.
/// Als Lebenszeichen gilt jede Ausgabezeile und jeder Fortschritt, den
/// <see cref="ProgressProbe"/> meldet. Das ist wichtig, weil adb seine
/// Prozentzeilen nicht in jeder Lage schreibt: Ohne den Zähler würde der
/// Wächter eine gesunde, nur stille Übertragung abwürgen.
/// </summary>
public sealed record ProcessLimits
{
    /// <summary>Gesamtzeit; <c>null</c> = unbegrenzt.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>Zeit ohne Lebenszeichen; <c>null</c> = unbegrenzt.</summary>
    public TimeSpan? IdleTimeout { get; init; }

    /// <summary>
    /// Ein Zähler, der beim Arbeiten wächst – üblicherweise die Zahl der bisher
    /// geschriebenen Bytes. Wächst er, gilt der Aufruf als lebendig.
    /// </summary>
    public Func<long>? ProgressProbe { get; init; }

    /// <summary>Ohne jede Grenze – nur für Aufrufe, die der Benutzer selbst abbrechen kann.</summary>
    public static readonly ProcessLimits None = new();

    public static ProcessLimits After(TimeSpan timeout) => new() { Timeout = timeout };

    public static ProcessLimits Idle(TimeSpan idleTimeout, Func<long>? progressProbe = null) =>
        new() { IdleTimeout = idleTimeout, ProgressProbe = progressProbe };

    /// <summary>
    /// Liefert einen Zähler über die Bytes unter <paramref name="path"/>. Er
    /// dient dem Wächter als Lebenszeichen, wenn adb selbst nichts schreibt.
    /// Wie oft gezählt wird, bestimmt der Wächter – ein Ordner kann viele
    /// Dateien haben, und das Nachzählen soll die Übertragung nicht bremsen.
    /// </summary>
    public static Func<long> BytesAt(string path)
    {
        var value = 0L;

        return () =>
        {
            try
            {
                if (File.Exists(path))
                {
                    value = new FileInfo(path).Length;
                }
                else if (Directory.Exists(path))
                {
                    value = new DirectoryInfo(path)
                        .EnumerateFiles("*", SearchOption.AllDirectories)
                        .Sum(f => f.Length);
                }
            }
            catch (Exception)
            {
                // Wird gerade geschrieben oder ist weg – dann zählt nur die Ausgabe.
            }

            return value;
        };
    }
}

/// <summary>Startet externe Prozesse (adb) und sammelt deren Ausgabe ein.</summary>
public static class ProcessRunner
{
    /// <summary>Wie oft der Wächter nachsieht.</summary>
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// Wie lange nach dem Abschießen auf das Ende gewartet wird. Ein Wert ist
    /// hier Pflicht: Die wartenden Aufrufe von <see cref="Process"/> haben ohne
    /// Angabe <em>kein</em> Zeitlimit, und genau dort bleibt die Anwendung sonst
    /// stehen – auch dann noch, wenn der Prozess längst beendet ist, aber ein
    /// Enkelprozess die Ausgabeleitung weiter offen hält.
    /// </summary>
    private static readonly TimeSpan KillGrace = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Kurzer Aufruf mit fester Zeitgrenze für Auskünfte wie "dpkg -S …".
    /// Fehlt das Programm, ist das kein Fehler, sondern schlicht ein Nein.
    /// </summary>
    public static bool TryRunQuick(string fileName, string arguments, out string output, int timeoutMs = 4000)
    {
        output = string.Empty;

        try
        {
            using var process = Process.Start(new ProcessStartInfo(fileName, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });

            if (process is null)
            {
                return false;
            }

            if (!process.WaitForExit(timeoutMs))
            {
                TryKill(process);
                return false;
            }

            output = process.StandardOutput.ReadToEnd().Trim();
            return process.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static async Task<ProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken ct = default,
        Action<string>? onOutputLine = null,
        Action<string>? onErrorLine = null,
        ProcessLimits? limits = null)
    {
        limits ??= ProcessLimits.None;

        var startInfo = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var watchdog = new Watchdog(limits, ct);

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                return;
            }

            watchdog.Touch();

            lock (stdout)
            {
                stdout.Append(e.Data).Append('\n');
            }

            onOutputLine?.Invoke(e.Data);
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                return;
            }

            watchdog.Touch();

            lock (stderr)
            {
                stderr.Append(e.Data).Append('\n');
            }

            onErrorLine?.Invoke(e.Data);
        };

        Start(process, fileName);

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.StandardInput.Close();
        watchdog.Start();

        string Collected()
        {
            lock (stdout)
            {
                lock (stderr)
                {
                    return (stdout.ToString() + stderr).Trim();
                }
            }
        }

        try
        {
            await process.WaitForExitAsync(watchdog.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            watchdog.Throw(fileName, arguments, Collected());
            throw;
        }

        // Nur mit Zeitgrenze: Ohne Angabe wartet dieser Aufruf endlos auf das
        // Ende der Ausgabeverarbeitung – und damit auf jeden Enkelprozess, der
        // die Leitung noch offen hält.
        process.WaitForExit((int)KillGrace.TotalMilliseconds);

        string output;
        string error;
        lock (stdout)
        {
            output = stdout.ToString();
        }

        lock (stderr)
        {
            error = stderr.ToString();
        }

        return new ProcessResult(process.ExitCode, output, error);
    }

    /// <summary>
    /// Startet einen Prozess und schreibt dessen Standardausgabe binärsicher in eine Datei.
    /// Wird für <c>adb exec-out</c> gebraucht (tar-Ströme dürfen nicht als Text behandelt werden).
    /// Als Lebenszeichen zählen hier die geschriebenen Bytes selbst.
    /// </summary>
    public static async Task<ProcessResult> RunToFileAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string targetPath,
        CancellationToken ct = default,
        ProcessLimits? limits = null)
    {
        limits ??= ProcessLimits.None;

        var startInfo = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        using var watchdog = new Watchdog(limits, ct);

        Start(process, fileName);

        // Die Eingabeleitung sofort schließen: Sonst erbt adb unsere eigene und
        // kann auf einer Kommandozeile auf eine Eingabe warten, die nie kommt.
        process.StandardInput.Close();
        watchdog.Start();

        var errorTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await using (var file = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                var source = process.StandardOutput.BaseStream;

                while (true)
                {
                    var read = await source.ReadAsync(buffer, watchdog.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    watchdog.Touch();
                    await file.WriteAsync(buffer.AsMemory(0, read), watchdog.Token).ConfigureAwait(false);
                }
            }

            await process.WaitForExitAsync(watchdog.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            watchdog.Throw(fileName, arguments, string.Empty);
            throw;
        }

        process.WaitForExit((int)KillGrace.TotalMilliseconds);

        var error = await WithGraceAsync(errorTask).ConfigureAwait(false);
        return new ProcessResult(process.ExitCode, string.Empty, error);
    }

    private static void Start(Process process, string fileName)
    {
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new AdbException(Loc.Tr(
                $"Der Prozess '{fileName}' konnte nicht gestartet werden: {ex.Message}",
                $"The process '{fileName}' could not be started: {ex.Message}"), ex);
        }
    }

    /// <summary>Wartet begrenzt auf ein Leseergebnis; danach gilt es als leer.</summary>
    private static async Task<string> WithGraceAsync(Task<string> task)
    {
        var finished = await Task.WhenAny(task, Task.Delay(KillGrace)).ConfigureAwait(false);
        return finished == task ? await task.ConfigureAwait(false) : string.Empty;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (process.HasExited)
            {
                return;
            }

            process.Kill(entireProcessTree: true);

            // Auch das Abschießen braucht eine Grenze: Hängt der Prozess
            // unkündbar im Treiber, wartet die Anwendung sonst hier.
            process.WaitForExit((int)KillGrace.TotalMilliseconds);
        }
        catch (Exception)
        {
            // Der Prozess ist bereits beendet oder darf nicht beendet werden.
        }
    }

    /// <summary>
    /// Der Wächter: Er hält fest, wann es zuletzt ein Lebenszeichen gab, und
    /// bricht den Aufruf ab, wenn eine der Grenzen überschritten ist. Der
    /// Abbruch des Benutzers läuft durch denselben Token – unterschieden wird
    /// hinterher an <see cref="Reason"/>.
    /// </summary>
    private sealed class Watchdog : IDisposable
    {
        private readonly ProcessLimits _limits;
        private readonly CancellationToken _userToken;
        private readonly CancellationTokenSource _cts;
        private readonly Stopwatch _total = Stopwatch.StartNew();

        private long _lastSignTicks;
        private long _lastProgress;
        private Task? _loop;

        public Watchdog(ProcessLimits limits, CancellationToken userToken)
        {
            _limits = limits;
            _userToken = userToken;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(userToken);

            // Elapsed.Ticks, nicht ElapsedTicks: Letzteres zählt in der Taktrate
            // der Uhr des Rechners, nicht in den Ticks von TimeSpan.
            _lastSignTicks = _total.Elapsed.Ticks;
        }

        public CancellationToken Token => _cts.Token;

        public ProcessTimeout Reason { get; private set; } = ProcessTimeout.None;

        /// <summary>Ein Lebenszeichen: Ausgabe oder geschriebene Bytes.</summary>
        public void Touch() => Interlocked.Exchange(ref _lastSignTicks, _total.Elapsed.Ticks);

        public void Start()
        {
            if (_limits.Timeout is null && _limits.IdleTimeout is null)
            {
                return;
            }

            // Den Ausgangsstand des Zählers merken, damit schon vorhandene Bytes
            // nicht als frischer Fortschritt durchgehen.
            if (_limits.ProgressProbe is not null)
            {
                try
                {
                    _lastProgress = _limits.ProgressProbe();
                }
                catch (Exception)
                {
                    _lastProgress = 0;
                }
            }

            _loop = Task.Run(LoopAsync, CancellationToken.None);
        }

        private async Task LoopAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(Tick);
                var probeEvery = ProbeInterval();
                var lastProbe = TimeSpan.Zero;

                while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
                {
                    // Den Zähler regelmäßig ansehen, nicht erst wenn die Stille
                    // schon zu lang ist: Sonst entscheidet ein zufällig alter
                    // Wert darüber, ob eine laufende Übertragung abgewürgt wird.
                    if (probeEvery > TimeSpan.Zero && _total.Elapsed - lastProbe >= probeEvery)
                    {
                        lastProbe = _total.Elapsed;
                        Progressed();
                    }

                    if (_limits.Timeout is { } total && _total.Elapsed > total)
                    {
                        Trip(ProcessTimeout.Total);
                        return;
                    }

                    if (_limits.IdleTimeout is { } idle && Silence() > idle)
                    {
                        Trip(ProcessTimeout.Idle);
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Der Aufruf ist vorbei oder wurde abgebrochen.
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>
        /// Wie oft der Zähler befragt wird: oft genug, um Fortschritt sicher vor
        /// der Stille-Grenze zu bemerken, selten genug, um nicht zu bremsen.
        /// </summary>
        private TimeSpan ProbeInterval()
        {
            // Ohne Stille-Grenze wird der Zähler gar nicht gebraucht.
            if (_limits.IdleTimeout is not { } idle)
            {
                return Timeout.InfiniteTimeSpan;
            }

            // Ein Viertel der Stille-Grenze: So wird Fortschritt sicher vor
            // deren Ablauf bemerkt (mindestens vier Blicke je Fenster), ohne
            // öfter nachzusehen als nötig – das Nachzählen kann bei einem
            // Zielordner mit vielen Dateien selbst Arbeit sein.
            var quarter = TimeSpan.FromTicks(idle.Ticks / 4);

            if (quarter < Tick)
            {
                return Tick;
            }

            var ceiling = TimeSpan.FromSeconds(30);
            return quarter < ceiling ? quarter : ceiling;
        }

        private TimeSpan Silence() =>
            TimeSpan.FromTicks(_total.Elapsed.Ticks - Interlocked.Read(ref _lastSignTicks));

        /// <summary>Hat der Fortschrittszähler seit dem letzten Blick zugelegt?</summary>
        private bool Progressed()
        {
            if (_limits.ProgressProbe is null)
            {
                return false;
            }

            long current;
            try
            {
                current = _limits.ProgressProbe();
            }
            catch (Exception)
            {
                // Lässt sich der Zähler nicht lesen, zählt nur die Ausgabe.
                return false;
            }

            if (current <= Interlocked.Read(ref _lastProgress))
            {
                return false;
            }

            Interlocked.Exchange(ref _lastProgress, current);
            Touch();
            return true;
        }

        private void Trip(ProcessTimeout reason)
        {
            Reason = reason;

            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>
        /// Wirft die passende Meldung, wenn der Wächter zugeschlagen hat. Beim
        /// Abbruch durch den Benutzer kehrt der Aufruf zurück, damit die
        /// übliche <see cref="OperationCanceledException"/> weiterläuft.
        /// </summary>
        public void Throw(string fileName, IReadOnlyList<string> arguments, string collected)
        {
            if (Reason == ProcessTimeout.None || _userToken.IsCancellationRequested)
            {
                return;
            }

            var call = Path.GetFileName(fileName) + " " + string.Join(" ", arguments);
            var seconds = (int)(_limits.IdleTimeout ?? _limits.Timeout ?? TimeSpan.Zero).TotalSeconds;

            var message = Reason == ProcessTimeout.Idle
                ? Loc.Tr(
                    $"„{call}“ hat {seconds} s lang kein Lebenszeichen mehr gegeben und wurde beendet. " +
                    "Das Gerät antwortet nicht mehr – bitte das Kabel prüfen und es erneut versuchen.",
                    $"\"{call}\" showed no sign of life for {seconds} s and was stopped. " +
                    "The device has stopped responding – please check the cable and try again.")
                : Loc.Tr(
                    $"„{call}“ war nach {seconds} s nicht fertig und wurde beendet.",
                    $"\"{call}\" did not finish within {seconds} s and was stopped.");

            throw new AdbTimeoutException(
                string.IsNullOrEmpty(collected) ? message : message + Environment.NewLine + collected,
                Reason);
        }

        public void Dispose()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            // Der Wächter soll nicht über den Aufruf hinaus weiterlaufen.
            try
            {
                _loop?.Wait(KillGrace);
            }
            catch (Exception)
            {
            }

            _cts.Dispose();
        }
    }
}

public class AdbException : Exception
{
    public AdbException(string message) : base(message)
    {
    }

    public AdbException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// Ein adb-Aufruf blieb stehen und wurde vom Wächter beendet. Eigener Typ,
/// damit die Oberfläche „hängt“ von „abgebrochen“ und „fehlgeschlagen“
/// unterscheiden und dem Benutzer etwas Brauchbares sagen kann.
/// </summary>
public sealed class AdbTimeoutException : AdbException
{
    public AdbTimeoutException(string message, ProcessTimeout reason) : base(message)
    {
        Reason = reason;
    }

    public ProcessTimeout Reason { get; }
}
