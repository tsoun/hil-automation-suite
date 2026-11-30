using System.Globalization;
using System.Windows.Data;

namespace HilAutomationSuite
{
    // NumberBox values are double?, while the settings are int or
    // double. An emptied box keeps the previous setting.
    public sealed class NumberConverter : IValueConverter
    {
        public object? Convert(
            object? value,
            Type targetType,
            object? parameter,
            CultureInfo culture) =>
            value == null
                ? null
                : System.Convert.ToDouble(value, CultureInfo.InvariantCulture);

        public object? ConvertBack(
            object? value,
            Type targetType,
            object? parameter,
            CultureInfo culture) =>
            value is double number
                ? System.Convert.ChangeType(number, targetType, CultureInfo.InvariantCulture)
                : Binding.DoNothing;
    }
}
