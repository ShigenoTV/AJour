using System.ComponentModel;

namespace AJour.App;

/// <summary>Une sonde, avec sa valeur la plus haute depuis l'ouverture de l'onglet.</summary>
public sealed class TemperatureRow(TemperatureReading reading) : INotifyPropertyChanged
{
    private TemperatureReading _reading = reading;
    private double _max = reading.Value;

    public string Id => _reading.Id;
    public string Device => _reading.Device;
    public string Sensor => _reading.Sensor;
    public string Value => $"{_reading.Value:0} °C";
    public string Max => $"max. {_max:0} °C";
    public string? Warning => _reading.Level switch { 2 => "Trop chaud", 1 => "Chaud", _ => null };

    public void Update(TemperatureReading reading)
    {
        _reading = reading;
        _max = Math.Max(_max, reading.Value);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
