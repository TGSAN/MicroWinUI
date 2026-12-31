using System;
using System.Numerics;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;

namespace MicroWinUI.Settings
{
    /// <summary>
    /// Windows 11 Fluent Design 2 风格设置宿主页面，通过 UWP 原生 NavigationView + Frame 驱动子页面与系统导航过渡动画。
    /// </summary>
    public sealed partial class SettingsPage : Page
    {
        private readonly GlobalHotkeyManager _hotkeyManager;
        private bool _isLoaded;
        private bool _hasInitializedNavSelection;

        public SettingsPage(GlobalHotkeyManager hotkeyManager)
        {
            _hotkeyManager = hotkeyManager;

            this.InitializeComponent();
            MainNavView.SelectedItem = HotkeysNavItem;

            this.Loaded += SettingsPage_Loaded;
            this.Unloaded += SettingsPage_Unloaded;
            this.ActualThemeChanged += (s, e) => ApplyNavigationPaneChrome();
        }

        private void SettingsPage_Loaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = true;
            if (ContentFrame != null && ContentFrame.Content == null)
            {
                NavigateToTag("Hotkeys", new SuppressNavigationTransitionInfo());
            }

            ApplyNavigationPaneChrome();
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
            {
                if (_isLoaded) ApplyNavigationPaneChrome();
            });
        }

        private void SettingsPage_Unloaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = false;
            CancelCaptureIfActive();
        }

        public void CancelCaptureIfActive()
        {
            (ContentFrame?.Content as SettingsHotkeysPage)?.CancelCaptureIfActive();
            (ContentFrame?.Content as SettingsConfigPage)?.CancelDialogIfActive();
        }

        private void MainNavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            string tag = (args.SelectedItem as NavigationViewItem)?.Tag?.ToString() ?? "Hotkeys";
            NavigationTransitionInfo transitionInfo = _hasInitializedNavSelection
                ? (args.RecommendedNavigationTransitionInfo ?? new EntranceNavigationTransitionInfo())
                : new SuppressNavigationTransitionInfo();

            NavigateToTag(tag, transitionInfo);
            _hasInitializedNavSelection = true;
        }

        private void NavigateToTag(string tag, NavigationTransitionInfo transitionInfo)
        {
            if (ContentFrame == null) return;

            Type targetPageType;
            object parameter = null;
            switch (tag)
            {
                case "Config":
                    targetPageType = typeof(SettingsConfigPage);
                    break;
                case "About":
                    targetPageType = typeof(SettingsAboutPage);
                    break;
                default:
                    targetPageType = typeof(SettingsHotkeysPage);
                    parameter = _hotkeyManager;
                    break;
            }

            if (ContentFrame.CurrentSourcePageType == targetPageType) return;

            CancelCaptureIfActive();
            ContentFrame.Navigate(targetPageType, parameter, transitionInfo);
        }

        private void ApplyNavigationPaneChrome()
        {
            if (MainNavView == null) return;
            var transparent = new SolidColorBrush(Colors.Transparent);
            var zero = new Thickness(0);

            void ClearElementShadowTree(DependencyObject node)
            {
                if (node == null) return;
                if (node is UIElement uie)
                {
                    try { uie.Shadow = null; } catch { }
                    try { uie.Translation = Vector3.Zero; } catch { }
                }
                int count = VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++)
                {
                    ClearElementShadowTree(VisualTreeHelper.GetChild(node, i));
                }
            }

            void WalkPane(DependencyObject root)
            {
                if (root == null) return;
                if (root is FrameworkElement fe)
                {
                    // 严禁修改 ContentGrid，完整保留右侧内容画布原本的 SunValley 底色、左上圆角与细描边
                    if (fe.Name == "RootSplitView" && fe is SplitView sv)
                    {
                        sv.PaneBackground = transparent;
                        sv.Background = transparent;
                        sv.BorderThickness = zero;
                    }
                    else if (fe.Name == "PaneRoot")
                    {
                        if (fe is Grid pg)
                        {
                            pg.Background = transparent;
                            pg.BorderBrush = transparent;
                            pg.BorderThickness = zero;
                        }
                        else if (fe is Border pb)
                        {
                            pb.Background = transparent;
                            pb.BorderBrush = transparent;
                            pb.BorderThickness = zero;
                        }
                        ClearElementShadowTree(fe);
                    }
                    else if (fe.Name == "PaneContentGrid" || fe.Name == "ShadowWrapper")
                    {
                        if (fe is Grid g)
                        {
                            g.Background = transparent;
                            g.BorderBrush = transparent;
                            g.BorderThickness = zero;
                        }
                        else if (fe is Border b)
                        {
                            b.Background = transparent;
                            b.BorderBrush = transparent;
                            b.BorderThickness = zero;
                        }
                        try { fe.Shadow = null; } catch { }
                        try { fe.Translation = Vector3.Zero; } catch { }
                    }
                    else if (fe.Name == "PaneBorder")
                    {
                        if (fe is Border border)
                        {
                            border.BorderBrush = transparent;
                            border.BorderThickness = zero;
                            border.Background = transparent;
                        }
                        fe.Visibility = Visibility.Collapsed;
                    }
                    else if (fe.Name == "MenuItemsHost" && fe is Windows.UI.Xaml.Controls.Control itemsHost)
                    {
                        // 从列表内部对称缩进，避免外层 Margin 把项宽撑出 OpenPaneLength 导致右侧圆角被裁剪
                        itemsHost.Padding = new Thickness(8, 8, 8, 8);
                    }
                }

                int count = VisualTreeHelper.GetChildrenCount(root);
                for (int i = 0; i < count; i++)
                {
                    WalkPane(VisualTreeHelper.GetChild(root, i));
                }
            }

            WalkPane(MainNavView);
        }
    }
}
