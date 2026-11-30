using System.Globalization;
using System.Windows;
using System.Windows.Markup;

namespace HilAutomationSuite
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            // Bindings format numbers with the Windows regional
            // settings, like the rest of the app, instead of WPF's
            // default en-US.
            FrameworkElement.LanguageProperty.OverrideMetadata(
                typeof(FrameworkElement),
                new FrameworkPropertyMetadata(
                    XmlLanguage.GetLanguage(
                        CultureInfo.CurrentCulture.IetfLanguageTag)));

            base.OnStartup(e);
        }
    }
}
