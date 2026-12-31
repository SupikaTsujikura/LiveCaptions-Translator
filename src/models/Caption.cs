using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;

using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.models
{
    public class BilingualLineItem
    {
        public string Orig { get; set; } = string.Empty;
        public string Trans { get; set; } = string.Empty;
        public bool IsLatest { get; set; }
        public bool IsDraft { get; set; }
        public double LineOpacity => IsDraft ? 0.62 : (IsLatest ? 1.0 : 0.72);
    }

    public class Caption : INotifyPropertyChanged
    {
        public const int MAX_CONTEXTS = 10;

        private static Caption? instance = null;
        public event PropertyChangedEventHandler? PropertyChanged;

        private string displayOriginalCaption = string.Empty;
        private string displayTranslatedCaption = string.Empty;
        private string overlayOriginalCaption = " ";
        private string overlayCurrentTranslation = " ";
        private string overlayNoticePrefix = " ";
        private string overlayDraftOriginal = string.Empty;
        private string overlayDraftTranslation = string.Empty;

        public string OriginalCaption { get; set; } = string.Empty;
        public string TranslatedCaption { get; set; } = string.Empty;

        public Queue<TranslationHistoryEntry> Contexts { get; } = new(MAX_CONTEXTS);

        public IEnumerable<TranslationHistoryEntry> AwareContexts => GetPreviousContexts(Translator.Setting.NumContexts);
        public string AwareContextsCaption => GetPreviousText(Translator.Setting.NumContexts, TextType.Caption);

        public IEnumerable<TranslationHistoryEntry> DisplayLogCards =>
            GetPreviousContexts(Translator.Setting.DisplaySentences).Reverse();

        /// <summary>
        /// Clean stacked vertical list of complete bilingual sentences (oldest -> newest),
        /// plus an optional in-progress draft preview line at the bottom.
        /// </summary>
        public List<BilingualLineItem> OverlayBilingualLines
        {
            get
            {
                int maxLines = Math.Max(1, Translator.Setting?.DisplaySentences ?? 3);
                var items = new List<BilingualLineItem>();

                var valid = Contexts
                    .Where(e => e != null &&
                                !string.IsNullOrWhiteSpace(e.TranslatedText) &&
                                string.CompareOrdinal(e.TranslatedText, "N/A") != 0 &&
                                !e.TranslatedText.Contains("[ERROR]") &&
                                !e.TranslatedText.Contains("[WARNING]"))
                    .TakeLast(maxLines)
                    .ToList();

                for (int i = 0; i < valid.Count; i++)
                {
                    var e = valid[i];
                    string cleanTrans = RegexPatterns.NoticePrefix().Replace(e.TranslatedText, "").Trim();
                    items.Add(new BilingualLineItem
                    {
                        Orig = e.SourceText?.Trim() ?? string.Empty,
                        Trans = cleanTrans,
                        IsLatest = (i == valid.Count - 1) && string.IsNullOrWhiteSpace(overlayDraftTranslation),
                        IsDraft = false
                    });
                }

                // If nothing committed yet (or showing an error/status/paused message), show current live text
                if (items.Count == 0 && !string.IsNullOrWhiteSpace(overlayCurrentTranslation))
                {
                    items.Add(new BilingualLineItem
                    {
                        Orig = overlayOriginalCaption?.Trim() ?? string.Empty,
                        Trans = overlayCurrentTranslation.Trim(),
                        IsLatest = true,
                        IsDraft = false
                    });
                }
                else if (!string.IsNullOrWhiteSpace(overlayCurrentTranslation) &&
                         (overlayCurrentTranslation.Contains("[ERROR]") || overlayCurrentTranslation.Contains("[WARNING]")))
                {
                    items.Add(new BilingualLineItem
                    {
                        Orig = string.Empty,
                        Trans = overlayCurrentTranslation.Trim(),
                        IsLatest = true,
                        IsDraft = false
                    });
                }

                if (!string.IsNullOrWhiteSpace(overlayDraftTranslation))
                {
                    items.Add(new BilingualLineItem
                    {
                        Orig = overlayDraftOriginal,
                        Trans = "… " + overlayDraftTranslation,
                        IsLatest = false,
                        IsDraft = true
                    });
                }

                return items;
            }
        }

        public string DisplayOriginalCaption
        {
            get => displayOriginalCaption;
            set
            {
                displayOriginalCaption = value;
                OnPropertyChanged("DisplayOriginalCaption");
            }
        }
        public string DisplayTranslatedCaption
        {
            get => displayTranslatedCaption;
            set
            {
                displayTranslatedCaption = value;
                OnPropertyChanged("DisplayTranslatedCaption");
            }
        }

        public string OverlayOriginalCaption
        {
            get => overlayOriginalCaption;
            set
            {
                overlayOriginalCaption = value;
                OnPropertyChanged("OverlayOriginalCaption");
                OnPropertyChanged("OverlayBilingualLines");
            }
        }
        public string OverlayNoticePrefix
        {
            get => overlayNoticePrefix;
            set
            {
                overlayNoticePrefix = value;
                OnPropertyChanged("OverlayNoticePrefix");
            }
        }
        public string OverlayCurrentTranslation
        {
            get => overlayCurrentTranslation;
            set
            {
                overlayCurrentTranslation = value;
                OnPropertyChanged("OverlayCurrentTranslation");
                OnPropertyChanged("OverlayBilingualLines");
            }
        }
        public string OverlayDraftOriginal
        {
            get => overlayDraftOriginal;
            set
            {
                if (overlayDraftOriginal == value) return;
                overlayDraftOriginal = value;
                OnPropertyChanged("OverlayDraftOriginal");
                OnPropertyChanged("OverlayBilingualLines");
            }
        }
        public string OverlayDraftTranslation
        {
            get => overlayDraftTranslation;
            set
            {
                if (overlayDraftTranslation == value) return;
                overlayDraftTranslation = value;
                OnPropertyChanged("OverlayDraftTranslation");
                OnPropertyChanged("OverlayBilingualLines");
            }
        }

        public string OverlayPreviousTranslation =>
            GetPreviousText(Translator.Setting.DisplaySentences, TextType.Translation);

        private Caption()
        {
        }

        public static Caption GetInstance()
        {
            if (instance != null)
                return instance;
            instance = new Caption();
            return instance;
        }

        public string GetPreviousText(int count, TextType textType)
        {
            if (count <= 0 || Contexts.Count == 0)
                return string.Empty;

            var lines = Contexts
                .Reverse().Take(count).Reverse()
                .Select(entry => entry == null || string.CompareOrdinal(entry.TranslatedText, "N/A") == 0 ||
                                 entry.TranslatedText.Contains("[ERROR]") || entry.TranslatedText.Contains("[WARNING]")
                    ? ""
                    : (textType == TextType.Caption
                        ? entry.SourceText
                        : RegexPatterns.NoticePrefix().Replace(entry.TranslatedText, "").Trim()))
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();

            if (lines.Count == 0)
                return string.Empty;

            // Use clean line breaks instead of horizontally mashing sentences with "。"
            return string.Join("\n", lines) + "\n";
        }

        public IEnumerable<TranslationHistoryEntry> GetPreviousContexts(int count)
        {
            if (count <= 0 || Contexts.Count == 0)
                return [];

            return Contexts
                .Reverse().Take(count).Reverse()
                .Where(entry => entry != null && string.CompareOrdinal(entry.TranslatedText, "N/A") != 0 &&
                                !entry.TranslatedText.Contains("[ERROR]") &&
                                !entry.TranslatedText.Contains("[WARNING]"));
        }

        public void NotifyBilingualLinesChanged()
        {
            OnPropertyChanged("DisplayLogCards");
            OnPropertyChanged("OverlayPreviousTranslation");
            OnPropertyChanged("OverlayBilingualLines");
        }

        public void OnPropertyChanged([CallerMemberName] string propName = "")
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
        }
    }

    public enum TextType
    {
        Caption,
        Translation
    }
}
