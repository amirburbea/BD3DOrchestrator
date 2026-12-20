using System;
using System.Buffers;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace BD3DOrchestrator;

/// <summary>
/// Algorithmically formats <see cref="StereoStyle"/> enum names (e.g. <c>HalfTab</c> → <c>Half-TAB</c>, <c>FullSbs</c> → <c>Full-SBS</c>).
/// </summary>
public sealed class StereoStyleLabelConverter : IValueConverter
{
    private static readonly SearchValues<char> _formatChars = SearchValues.Create(['T', 'S']);

    public static string Format(StereoStyle style)
    {
        if (style is StereoStyle.MvHevc)
        {
            return "MV-HEVC";
        }
        string name = Enum.GetName(style) ?? style.ToString();
        int index = name.AsSpan().IndexOfAny(_formatChars);
        if (index < 0)
        {
            return name;
        }
        return string.Create(name.Length + 1, (name, index), static (output, state) =>
        {
            ReadOnlySpan<char> src = state.name;
            src[..state.index].CopyTo(output);
            output[state.index] = '-';
            src[state.index..].ToUpperInvariant(output[(state.index + 1)..]);
        });
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is StereoStyle style ? Format(style) : DependencyProperty.UnsetValue;
    }

    // One-way: the ComboBox binds the StereoStyle values themselves, never the labels.
    object IValueConverter.ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => DependencyProperty.UnsetValue;
}
