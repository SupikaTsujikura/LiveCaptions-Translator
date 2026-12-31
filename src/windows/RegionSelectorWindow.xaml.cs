using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace LiveCaptionsTranslator
{
    public partial class RegionSelectorWindow : Window
    {
        private bool isDragging = false;
        private Point startPoint;
        private Rect selectedLogicalRect;

        public string? SelectedRegion { get; private set; }

        public RegionSelectorWindow()
        {
            InitializeComponent();
            Left = SystemParameters.VirtualScreenLeft;
            Top = SystemParameters.VirtualScreenTop;
            Width = SystemParameters.VirtualScreenWidth;
            Height = SystemParameters.VirtualScreenHeight;

            Loaded += (_, _) =>
            {
                Canvas.SetLeft(HintBanner, Math.Max(20, (SystemParameters.PrimaryScreenWidth - HintBanner.ActualWidth) / 2));
                Activate();
                Focus();
            };
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                SelectedRegion = null;
                DialogResult = false;
                Close();
            }
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            isDragging = true;
            startPoint = e.GetPosition(RootCanvas);
            SelectionRect.Visibility = Visibility.Visible;
            SizeBadge.Visibility = Visibility.Visible;
            UpdateRect(startPoint);
            CaptureMouse();
        }

        private void Window_MouseMove(object sender, MouseEventArgs e)
        {
            if (!isDragging)
                return;
            UpdateRect(e.GetPosition(RootCanvas));
        }

        private void Window_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!isDragging)
                return;
            isDragging = false;
            ReleaseMouseCapture();
            UpdateRect(e.GetPosition(RootCanvas));

            if (selectedLogicalRect.Width >= 20 && selectedLogicalRect.Height >= 20)
            {
                var source = PresentationSource.FromVisual(this);
                double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
                double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

                int px = (int)Math.Round((Left + selectedLogicalRect.X) * dpiX);
                int py = (int)Math.Round((Top + selectedLogicalRect.Y) * dpiY);
                int pw = (int)Math.Round(selectedLogicalRect.Width * dpiX);
                int ph = (int)Math.Round(selectedLogicalRect.Height * dpiY);

                SelectedRegion = $"{px},{py},{pw},{ph}";
                DialogResult = true;
            }
            else
            {
                SelectedRegion = null;
                DialogResult = false;
            }
            Close();
        }

        private void UpdateRect(Point current)
        {
            double x = Math.Min(startPoint.X, current.X);
            double y = Math.Min(startPoint.Y, current.Y);
            double w = Math.Abs(current.X - startPoint.X);
            double h = Math.Abs(current.Y - startPoint.Y);
            selectedLogicalRect = new Rect(x, y, w, h);

            Canvas.SetLeft(SelectionRect, x);
            Canvas.SetTop(SelectionRect, y);
            SelectionRect.Width = w;
            SelectionRect.Height = h;

            var source = PresentationSource.FromVisual(this);
            double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
            SizeText.Text = $"{(int)Math.Round(w * dpiX)} x {(int)Math.Round(h * dpiY)}";
            Canvas.SetLeft(SizeBadge, x);
            Canvas.SetTop(SizeBadge, Math.Max(4, y - 24));
        }

        /// <summary>
        /// Briefly flashes a click-through glowing border on screen showing the exact physical capture box.
        /// </summary>
        public static void FlashRegionPreview(string regionStr, int durationMs = 2200)
        {
            try
            {
                var p = regionStr.Split(',');
                if (p.Length != 4) return;
                int px = int.Parse(p[0].Trim());
                int py = int.Parse(p[1].Trim());
                int pw = int.Parse(p[2].Trim());
                int ph = int.Parse(p[3].Trim());
                if (pw < 20 || ph < 20) return;

                var preview = new Window
                {
                    WindowStyle = WindowStyle.None,
                    AllowsTransparency = true,
                    Background = Brushes.Transparent,
                    Topmost = true,
                    ShowInTaskbar = false,
                    IsHitTestVisible = false,
                    ResizeMode = ResizeMode.NoResize,
                    Content = new Border
                    {
                        BorderBrush = new SolidColorBrush(Color.FromRgb(76, 194, 255)),
                        BorderThickness = new Thickness(3),
                        Background = new SolidColorBrush(Color.FromArgb(30, 76, 194, 255)),
                        CornerRadius = new CornerRadius(4)
                    }
                };

                preview.Loaded += (_, _) =>
                {
                    var src = PresentationSource.FromVisual(preview);
                    double dpiX = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
                    double dpiY = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
                    preview.Left = px / dpiX;
                    preview.Top = py / dpiY;
                    preview.Width = pw / dpiX;
                    preview.Height = ph / dpiY;
                };

                preview.Show();
                var timer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(durationMs)
                };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    try { preview.Close(); } catch { }
                };
                timer.Start();
            }
            catch { }
        }
    }
}
