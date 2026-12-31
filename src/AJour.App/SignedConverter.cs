using System.Globalization;
using System.Windows.Data;

namespace AJour.App;

/// <summary>Affiche l'état de signature : oui, NON, ou « ? » si Windows ne le donne pas.</summary>
public sealed class SignedConverter : IValueConverter
{
    public static SignedConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch { true => "oui", false => "NON", _ => "?" };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
