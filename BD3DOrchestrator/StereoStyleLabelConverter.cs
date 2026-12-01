using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace BD3DOrchestrator;

/// <summary>
/// Algorithmically formats <see cref="StereoStyle"/> enum names (e.g. <c>HalfTab</c> → <c>Half-TAB</c>, <c>FullSbs</c> → <c>Full-SBS</c>).
/// </summary>
public sealed class StereoStyleLabelConverter : IValueConverter
{
    public static string Format(StereoStyle style)
    {
        string name = Enum.GetName(style) ?? style.ToString();
        for (int i = 1; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]))
            {
                return $"{name[..i]}-{name[i..].ToUpperInvariant()}";
            }
        }
        return name;
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is StereoStyle style ? Format(style) : DependencyProperty.UnsetValue;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string text && Enum.TryParse(text.Replace("-", "", StringComparison.Ordinal), ignoreCase: true, out StereoStyle style)
            ? style
            : DependencyProperty.UnsetValue;
}
