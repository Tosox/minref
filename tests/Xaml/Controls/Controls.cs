using System.Windows;
using System.Windows.Controls;

namespace Fancy.Controls
{
    // A third-party WPF control library, used by tests/Xaml/App only from XAML: every use below lives in
    // the app's compiled BAML, none in its IL.

    public class Gauge : Control
    {
        public static readonly DependencyProperty ValueProperty =
            DependencyProperty.Register(nameof(Value), typeof(double), typeof(Gauge));

        public double Value
        {
            get => (double)GetValue(ValueProperty);
            set => SetValue(ValueProperty, value);
        }

        public string Unit { get; set; }

        public string NeverSet { get; set; }
    }

    public static class Dock
    {
        public static readonly DependencyProperty EdgeProperty =
            DependencyProperty.RegisterAttached("Edge", typeof(string), typeof(Dock));

        public static string GetEdge(DependencyObject element) => (string)element.GetValue(EdgeProperty);
        public static void SetEdge(DependencyObject element, string value) => element.SetValue(EdgeProperty, value);
    }

    public class Badge : ContentControl
    {
    }

    public class Unused : Control
    {
    }
}
