using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using costats.App.Services;
using costats.App.ViewModels;

namespace costats.App
{
    public partial class GlassWidgetWindow : Window
    {
        private const double WidgetMargin = 12;
        private const double EstimatedWidgetHeight = 560;
        private const int WM_WINDOWPOSCHANGING = 0x0046;
        private const int DWMWA_CLOAK = 13;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        private readonly SettingsWindow _settingsWindow;
        private readonly TaskbarPositionService _taskbarPosition;
        private HwndSource? _hwndSource;
        private bool _isUserPositioned;
        private bool _cloakUntilRendered;
        private int _revealGeneration;
        private EventHandler? _pendingRevealHandler;

        public GlassWidgetWindow(
            PulseViewModel viewModel,
            SettingsWindow settingsWindow,
            TaskbarPositionService taskbarPosition)
        {
            InitializeComponent();
            DataContext = viewModel;
            _settingsWindow = settingsWindow;
            _taskbarPosition = taskbarPosition;

            CardHost.HeadroomProvider = GetOverviewHeadroom;
            CardHost.IsTopAnchored = _taskbarPosition.GetWidgetPlacement(Width, EstimatedWidgetHeight, WidgetMargin).IsTopAnchored;

            SourceInitialized += OnSourceInitialized;
            IsVisibleChanged += OnIsVisibleChanged;
            MouseLeftButtonDown += OnMouseLeftButtonDown;
            Deactivated += OnDeactivated;
        }

        public void ShowDocked()
        {
            DockToTaskbar();

            if (IsVisible)
            {
                Activate();
                return;
            }

            var generation = PrepareCloakedReveal();
            Show();

            if (IsVisible && generation == _revealGeneration)
            {
                ScheduleUncloakAfterRender(generation);
                Activate();
                Focus();
            }
            else
            {
                CancelCloakedReveal();
            }
        }

        public void DockToTaskbar()
        {
            _isUserPositioned = false;

            MaxHeight = Math.Max(0.0, SystemParameters.WorkArea.Height - WidgetMargin * 2);
            if (!IsVisible)
            {
                // WPF defers DataContext binding activation on hidden windows until LayoutUpdated fires.
                CardHost.Measure(new Size(Width, MaxHeight));
                CardHost.Arrange(new Rect(0, 0, Width, CardHost.DesiredSize.Height));
                CardHost.UpdateLayout();
            }

            CardHost.Measure(new Size(Width, MaxHeight));
            var height = CardHost.DesiredSize.Height > 0 ? CardHost.DesiredSize.Height : EstimatedWidgetHeight;
            var placement = _taskbarPosition.GetWidgetPlacement(Width, height, WidgetMargin);
            CardHost.IsTopAnchored = placement.IsTopAnchored;

            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                var toDevice = _hwndSource?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
                var targetX = (int)Math.Round(placement.Position.X * toDevice.M11);
                var targetY = (int)Math.Round(placement.Position.Y * toDevice.M22);
                SetWindowPos(hwnd, IntPtr.Zero, targetX, targetY, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                return;
            }

            Left = placement.Position.X;
            Top = placement.Position.Y;
        }

        protected override void OnClosed(EventArgs e)
        {
            CancelCloakedReveal();
            _hwndSource?.RemoveHook(WndProc);
            _hwndSource = null;
            base.OnClosed(e);
        }

        private void OnSourceInitialized(object? sender, EventArgs e)
        {
            _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
            _hwndSource?.AddHook(WndProc);

            if (_cloakUntilRendered)
            {
                SetCloak(true);
            }
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!IsVisible)
            {
                CancelCloakedReveal();
            }
        }

        private int PrepareCloakedReveal()
        {
            CancelCloakedReveal();

            var generation = ++_revealGeneration;
            _cloakUntilRendered = true;
            SetCloak(true);
            return generation;
        }

        private void ScheduleUncloakAfterRender(int generation)
        {
            // Wait two CompositionTarget.Rendering ticks so the layered surface commits the new frame before uncloaking.
            var remainingTicks = 2;
            _pendingRevealHandler = (_, _) =>
            {
                if (generation != _revealGeneration || !IsVisible)
                {
                    CancelCloakedReveal();
                    return;
                }

                if (--remainingTicks > 0)
                {
                    return;
                }

                DetachRevealHandler();
                _cloakUntilRendered = false;
                SetCloak(false);
            };
            CompositionTarget.Rendering += _pendingRevealHandler;
        }

        private void CancelCloakedReveal()
        {
            _revealGeneration++;
            DetachRevealHandler();

            if (_cloakUntilRendered)
            {
                _cloakUntilRendered = false;
                SetCloak(false);
            }
        }

        private void DetachRevealHandler()
        {
            if (_pendingRevealHandler is not null)
            {
                CompositionTarget.Rendering -= _pendingRevealHandler;
                _pendingRevealHandler = null;
            }
        }

        private void SetCloak(bool cloak)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var value = cloak ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref value, sizeof(int));
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_WINDOWPOSCHANGING && lParam != IntPtr.Zero)
            {
                var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                if ((wp.flags & SWP_NOSIZE) == 0 && wp.cx > 0 && wp.cy > 0)
                {
                    AnchorWindowPos(hwnd, ref wp);
                    Marshal.StructureToPtr(wp, lParam, fDeleteOld: false);
                }
            }

            return IntPtr.Zero;
        }

        private void AnchorWindowPos(IntPtr hwnd, ref WINDOWPOS wp)
        {
            var compositionTarget = _hwndSource?.CompositionTarget;
            var toDevice = compositionTarget?.TransformToDevice ?? Matrix.Identity;
            var fromDevice = compositionTarget?.TransformFromDevice ?? Matrix.Identity;

            var widthDip = wp.cx * fromDevice.M11;
            var heightDip = wp.cy * fromDevice.M22;
            var placement = _taskbarPosition.GetWidgetPlacement(widthDip, heightDip, WidgetMargin);
            CardHost.IsTopAnchored = placement.IsTopAnchored;

            var hasExistingRect = GetWindowRect(hwnd, out var existingRect) &&
                                  existingRect.right > existingRect.left &&
                                  existingRect.bottom > existingRect.top;

            int targetX;
            int targetY;

            if (_isUserPositioned && hasExistingRect)
            {
                targetX = existingRect.left;
                targetY = placement.IsTopAnchored
                    ? existingRect.top
                    : existingRect.bottom - wp.cy;
            }
            else
            {
                targetX = (int)Math.Round(placement.Position.X * toDevice.M11);
                targetY = (int)Math.Round(placement.Position.Y * toDevice.M22);
            }

            if (hasExistingRect &&
                existingRect.left == targetX &&
                existingRect.top == targetY &&
                (wp.flags & SWP_NOMOVE) != 0)
            {
                return;
            }

            wp.x = targetX;
            wp.y = targetY;
            wp.flags &= ~SWP_NOMOVE;
        }

        private double GetOverviewHeadroom(double currentCardHeight)
        {
            var maxAdditionalHeight = Math.Max(0.0, MaxHeight - currentCardHeight);
            return OverviewPanel.GetRemainingExpansionHeadroom(maxAdditionalHeight);
        }

        private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // Allow dragging the window, but only if clicking on the background (not on buttons/controls)
            if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is System.Windows.Controls.Border or System.Windows.Controls.Grid or Window)
            {
                try
                {
                    _isUserPositioned = true;
                    DragMove();
                }
                catch (InvalidOperationException)
                {
                    // DragMove can throw if called at wrong time
                }
            }
        }

        private void OnDeactivated(object? sender, EventArgs e)
        {
            // Hide window when it loses focus (like a popup)
            Hide();
        }

        private void OnSettingsClick(object sender, RoutedEventArgs e)
        {
            _settingsWindow.ShowCentered();
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(
            IntPtr hwnd,
            int dwAttribute,
            ref int pvAttribute,
            int cbAttribute);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int X,
            int Y,
            int cx,
            int cy,
            uint uFlags);

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPOS
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x;
            public int y;
            public int cx;
            public int cy;
            public uint flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }
    }
}
