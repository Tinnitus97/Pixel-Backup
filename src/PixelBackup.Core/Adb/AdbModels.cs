using PixelBackup.Core.Localization;

namespace PixelBackup.Core.Adb;

/// <summary>Art des Root-Zugriffs, den adb auf dem Gerät hat.</summary>
public enum RootMode
{
    /// <summary>Kein Root – der Normalfall bei Seriengeräten.</summary>
    None,

    /// <summary>adbd läuft bereits als root (Entwickler-/userdebug-Abbild).</summary>
    AdbRoot,

    /// <summary>Root über den Befehl <c>su</c> (Magisk o. Ä.).</summary>
    Su
}

public enum AdbDeviceState
{
    Unknown,
    Device,
    Unauthorized,
    Offline,

    /// <summary>Gerät ist sichtbar, adb darf aber nicht zugreifen (fehlende udev-Regeln unter Linux).</summary>
    NoPermissions,

    Recovery,
    Sideload,
    Bootloader
}

/// <summary>Ein von <c>adb devices -l</c> gemeldetes Gerät.</summary>
public sealed class AdbDevice
{
    public string Serial { get; init; } = string.Empty;

    public AdbDeviceState State { get; init; } = AdbDeviceState.Unknown;

    public string Model { get; init; } = string.Empty;

    public string Product { get; init; } = string.Empty;

    public string DeviceName { get; init; } = string.Empty;

    public string TransportId { get; init; } = string.Empty;

    public bool IsWireless => Serial.Contains(':') && Serial.Count(c => c == '.') >= 3;

    public bool IsReady => State == AdbDeviceState.Device;

    public string DisplayName =>
        string.IsNullOrWhiteSpace(Model) ? Serial : Model.Replace('_', ' ');

    public string StateText => State switch
    {
        AdbDeviceState.Device => Loc.Tr("verbunden", "connected"),
        AdbDeviceState.Unauthorized => Loc.Tr(
            "nicht autorisiert – bitte USB-Debugging am Gerät bestätigen",
            "unauthorised – please confirm USB debugging on the device"),
        AdbDeviceState.Offline => Loc.Tr("offline", "offline"),
        AdbDeviceState.NoPermissions => Loc.Tr(
            "kein Zugriff – Geräteregeln fehlen (siehe „Komponenten“)",
            "no access – device rules missing (see \"Components\")"),
        AdbDeviceState.Recovery => Loc.Tr("Recovery-Modus", "recovery mode"),
        AdbDeviceState.Sideload => Loc.Tr("Sideload-Modus", "sideload mode"),
        AdbDeviceState.Bootloader => Loc.Tr("Bootloader/Fastboot", "bootloader/fastboot"),
        _ => Loc.Tr("unbekannt", "unknown")
    };

    public override string ToString() => $"{DisplayName} ({Serial}) – {StateText}";
}

/// <summary>Eine Datei auf dem Gerät inklusive Größe und Änderungszeit.</summary>
public sealed record RemoteFile(string Path, long Size, long ModifiedUnix)
{
    public DateTimeOffset Modified => DateTimeOffset.FromUnixTimeSeconds(ModifiedUnix);
}

/// <summary>Ein auf dem Gerät installiertes Anwendungspaket.</summary>
public sealed class InstalledPackage
{
    public string PackageName { get; init; } = string.Empty;

    public string VersionCode { get; init; } = string.Empty;

    public bool IsSystemApp { get; init; }

    public List<string> ApkPaths { get; } = new();

    public override string ToString() => PackageName;
}

/// <summary>Wie ein fehlgeschlagener adb-Aufruf einzuordnen ist.</summary>
public enum AdbFault
{
    /// <summary>Ein echter Fehler – wiederholen bringt nichts.</summary>
    None,

    /// <summary>Der Befehl kam nicht bis zum Gerät; ein zweiter Versuch ist gefahrlos.</summary>
    Transient,

    /// <summary>Der adb-Dienst ist hin oder veraltet und muss neu gestartet werden.</summary>
    ServerGone
}

/// <summary>
/// Die Zeitgrenzen der adb-Hülle. Sie sind einstellbar, damit die Tests nicht
/// minutenlang warten müssen – im Betrieb gelten die Vorgabewerte.
///
/// Der Zuschnitt folgt der Art des Aufrufs: Eine Auskunft, die nicht in
/// Sekunden kommt, kommt gar nicht; eine Übertragung dagegen darf Stunden
/// dauern und wird deshalb nicht nach der Gesamtzeit beurteilt, sondern danach,
/// ob sie noch Lebenszeichen von sich gibt.
/// </summary>
public sealed record AdbTimeouts
{
    /// <summary>Aufrufe an den adb-Dienst selbst: version, devices, connect …</summary>
    public TimeSpan Server { get; init; } = TimeSpan.FromSeconds(25);

    /// <summary>Lesende Abfragen am Gerät (getprop, pm list, stat …).</summary>
    public TimeSpan Query { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Übertragungen: erlaubte Stille, nicht Gesamtdauer.</summary>
    public TimeSpan TransferIdle { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Durchsuchen des Gerätespeichers (<c>find</c>, <c>du</c>). Das kann auf
    /// einem vollen Telefon ein paar Minuten dauern, liefert dabei aber
    /// ununterbrochen Zeilen – deshalb zählt auch hier die Stille, nicht die
    /// Gesamtdauer. Eine Gesamtgrenze würde gesunde Geräte abwürgen.
    /// </summary>
    public TimeSpan ScanIdle { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Vorgänge, die erst am Gerät bestätigt werden müssen (<c>adb backup</c>).
    /// Dort ist lange Stille normal: Der Benutzer sucht das Telefon.
    /// </summary>
    public TimeSpan ConfirmIdle { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Wie oft ein lesender Aufruf nach einem Transportfehler wiederholt wird.</summary>
    public int Attempts { get; init; } = 3;

    /// <summary>Wartezeit vor dem zweiten Versuch; der dritte wartet doppelt so lang.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(400);
}
