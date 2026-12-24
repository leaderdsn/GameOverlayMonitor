using System;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Markup;

namespace GameOverlayMonitor
{
    static class UiLanguage
    {
        static readonly bool English = typeof(UiLanguage).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Any(a => a.Key == "OverlayLanguage" && string.Equals(a.Value, "en-us", StringComparison.OrdinalIgnoreCase));

        public static readonly CultureInfo Culture = CultureInfo.GetCultureInfo(English ? "en-US" : "ru-RU");
        public static string L(string russian, string english) => English ? english : russian;
        public static string AppName => L("Игровой оверлей мониторинга", "Game overlay monitor");
        public static string DefaultTitle => L("Мониторинг", "Monitoring");

        [DllImport("kernel32.dll")]
        static extern ushort SetThreadUILanguage(ushort languageId);

        public static void Initialize()
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = Culture;
            CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = Culture;
            SetThreadUILanguage((ushort)Culture.LCID);
            FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
                new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(Culture.IetfLanguageTag)));
        }
    }
}
