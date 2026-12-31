using System.Windows;

using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator
{
    public partial class App : Application
    {
        App()
        {
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            Translator.Setting?.Save();

            Startup += (_, _) =>
            {
                LocalizationManager.ApplyLanguage(Translator.Setting?.UiLanguage);
                Translator.ApplyInputSourceMode();
            };

            Task.Run(() => Translator.SyncLoop());
            Task.Run(() => Translator.TranslateLoop());
            Task.Run(() => Translator.DisplayLoop());
        }

        private static void OnProcessExit(object? sender, EventArgs e)
        {
            try { Translator.ScreenOcrPipeline.Dispose(); } catch { }
            try { Translator.GeminiPipeline.Dispose(); } catch { }
            if (Translator.Window != null)
            {
                try
                {
                    LiveCaptionsHandler.RestoreLiveCaptions(Translator.Window);
                    LiveCaptionsHandler.KillLiveCaptions(Translator.Window);
                }
                catch { }
            }
        }
    }
}
