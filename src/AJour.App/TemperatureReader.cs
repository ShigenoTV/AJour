using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

namespace AJour.App;

/// <param name="Level">0 normal, 1 chaud, 2 trop chaud.</param>
public sealed record TemperatureReading(string Id, string Device, string Sensor, double Value, int Level);

/// <summary>Lecture des sondes. Permet aussi de brancher un lecteur factice.</summary>
public interface ITemperatureReader : IDisposable
{
    /// <summary>Faux tant que le pilote PawnIO, nécessaire pour le processeur, n'est pas installé.</summary>
    bool CanReadProcessor { get; }
    IReadOnlyList<TemperatureReading> Read();
    /// <summary>À appeler après l'installation de PawnIO.</summary>
    void Restart();
}

/// <summary>
/// Températures lues avec LibreHardwareMonitor. La carte graphique et les disques répondent
/// directement. Le processeur et la carte mère demandent un pilote noyau, PawnIO, qu'AJour
/// n'installe que si l'utilisateur le demande. Aucun appel simultané : un seul thread à la fois.
/// </summary>
internal sealed class TemperatureReader : ITemperatureReader
{
    private Computer? _computer;

    /// <summary>Relu à chaque fois : PawnIo.IsInstalled garde la valeur du premier appel.</summary>
    public bool CanReadProcessor
    {
        get
        {
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
            return key is not null;
        }
    }

    public IReadOnlyList<TemperatureReading> Read()
    {
        if (_computer is null)
        {
            var computer = new Computer
            {
                IsCpuEnabled = true, IsGpuEnabled = true, IsStorageEnabled = true, IsMotherboardEnabled = true,
            };
            computer.Open();
            _computer = computer;
        }
        var readings = new List<TemperatureReading>();
        foreach (var hardware in _computer.Hardware) Collect(hardware, hardware.Name, hardware.HardwareType, readings);
        return readings;
    }

    private static void Collect(IHardware hardware, string device, HardwareType type, List<TemperatureReading> readings)
    {
        hardware.Update();
        foreach (var sensor in hardware.Sensors)
        {
            if (sensor.SensorType == SensorType.Temperature && sensor.Value is { } value && IsPlausible(sensor.Name, value))
                readings.Add(new(sensor.Identifier.ToString(), device, sensor.Name, value, Level(Kind(type), value)));
        }
        foreach (var child in hardware.SubHardware) Collect(child, device, type, readings);
    }

    /// <summary>Écarte les sondes débranchées (0, 127 °C...) et les seuils que certains disques publient comme des sondes.</summary>
    internal static bool IsPlausible(string sensor, double value) =>
        value is > 5 and < 120
        && !new[] { "Warning", "Critical", "Limit", "Distance", "Resolution" }.Any(w => sensor.Contains(w, StringComparison.OrdinalIgnoreCase));

    internal enum DeviceKind { Chip, Disk, Board }

    private static DeviceKind Kind(HardwareType type) => type switch
    {
        HardwareType.Storage => DeviceKind.Disk,
        HardwareType.Cpu or HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel => DeviceKind.Chip,
        _ => DeviceKind.Board,
    };

    /// <summary>Repères prudents, communs à la plupart des modèles. Une sonde de carte mère n'est pas jugée.</summary>
    internal static int Level(DeviceKind kind, double value) => kind switch
    {
        DeviceKind.Chip => value >= 95 ? 2 : value >= 85 ? 1 : 0,
        DeviceKind.Disk => value >= 75 ? 2 : value >= 65 ? 1 : 0,
        _ => 0,
    };

    public void Restart() => Dispose();

    public void Dispose()
    {
        _computer?.Close();
        _computer = null;
    }
}
