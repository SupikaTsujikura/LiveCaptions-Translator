using System.Windows;

namespace LiveCaptionsTranslator.utils
{
    public static class LocalizationManager
    {
        private static ResourceDictionary? currentDict;

        public static string CurrentLanguage { get; private set; } = "zh-CN";

        public static void ApplyLanguage(string? langCode)
        {
            string normalized = string.Equals(langCode, "en-US", StringComparison.OrdinalIgnoreCase)
                ? "en-US"
                : "zh-CN";

            var app = Application.Current;
            if (app == null)
            {
                CurrentLanguage = normalized;
                return;
            }

            void ApplyOnUi()
            {
                var uri = new Uri($"pack://application:,,,/src/Resources/Strings.{normalized}.xaml", UriKind.Absolute);
                var newDict = new ResourceDictionary { Source = uri };

                var merged = app.Resources.MergedDictionaries;
                if (currentDict != null)
                {
                    merged.Remove(currentDict);
                }
                else
                {
                    var existing = merged.FirstOrDefault(d =>
                        d.Source != null && d.Source.OriginalString.Contains("Strings.", StringComparison.OrdinalIgnoreCase));
                    if (existing != null)
                        merged.Remove(existing);
                }

                merged.Add(newDict);
                currentDict = newDict;
                CurrentLanguage = normalized;
            }

            if (app.Dispatcher.CheckAccess())
                ApplyOnUi();
            else
                app.Dispatcher.Invoke(ApplyOnUi);
        }

        public static string Get(string key, string fallback = "")
        {
            try
            {
                if (Application.Current?.TryFindResource(key) is string value)
                    return value;
            }
            catch { }
            return string.IsNullOrEmpty(fallback) ? key : fallback;
        }
    }
}
