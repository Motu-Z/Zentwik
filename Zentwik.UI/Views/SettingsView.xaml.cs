using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Navigation;
using Zentwik.UI.ViewModels;

namespace Zentwik.UI.Views;

/// <summary>通用（杂项）设置页</summary>
public partial class SettingsView : UserControl
{
    /// <summary>面板完全展开时的高度（一行设置行，64）。</summary>
    private const double PanelExpandedHeight = 64;

    public SettingsView()
    {
        InitializeComponent();

        // 【必须在这里直接订阅 PropertyChanged】。
        if (DataContext is SettingsViewModel initialVm)
        {
            initialVm.PropertyChanged += OnVmPropertyChanged;
            _subscribedVm = initialVm;
        }

        // 视图加载完成后再解除 HueValue 的初始化保护 。
        Loaded += (_, _) =>
        {
            if (DataContext is SettingsViewModel vm)
            {
                vm.OnViewLoaded();
                ApplyPanelState(vm.IsColorPanelVisible, animate: false);
            }
        };

        // 换 VM 时的兜底（正常路径不会触发，但保留以防万一）
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is SettingsViewModel oldVm)
        {
            oldVm.PropertyChanged -= OnVmPropertyChanged;
        }

        if (e.NewValue is SettingsViewModel newVm)
        {
            // 构造函数里已经订阅过初始 VM，这里再订阅一次会重复触发动画。
            // 去重：同一个 VM 不重复订阅。
            if (!ReferenceEquals(newVm, _subscribedVm))
            {
                _subscribedVm?.PropertyChanged -= OnVmPropertyChanged;
                newVm.PropertyChanged += OnVmPropertyChanged;
                _subscribedVm = newVm;
            }

            ApplyPanelState(newVm.IsColorPanelVisible, animate: false);
        }
    }

    /// <summary>当前已订阅 PropertyChanged 的 VM（用于避免重复订阅）。</summary>
    private SettingsViewModel? _subscribedVm;

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.IsColorPanelVisible)
            && sender is SettingsViewModel vm)
        {
            ApplyPanelState(vm.IsColorPanelVisible, animate: true);
        }
    }

    /// <summary>按目标状态执行展开 / 收起动画</summary>
    private void ApplyPanelState(bool expanded, bool animate)
    {
        if (expanded)
        {
            ColorPanelHost.Visibility = Visibility.Visible;
        }

        var height = new DoubleAnimation
        {
            To = expanded ? PanelExpandedHeight : 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(animate ? 180 : 0)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        var opacity = new DoubleAnimation
        {
            To = expanded ? 1 : 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(animate ? 180 : 0)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        var storyboard = new Storyboard();
        storyboard.Children.Add(height);
        storyboard.Children.Add(opacity);
        Storyboard.SetTarget(height, ColorPanelHost);
        Storyboard.SetTargetProperty(height, new PropertyPath(Grid.HeightProperty));
        Storyboard.SetTarget(opacity, ColorPanelBody);
        Storyboard.SetTargetProperty(opacity, new PropertyPath(UIElement.OpacityProperty));

        // 收起动画播完再真正隐藏，否则会瞬间消失（没有动画效果）
        if (!expanded)
        {
            storyboard.Completed += (_, _) =>
            {
                if (!IsPanelExpanded())
                {
                    ColorPanelHost.Visibility = Visibility.Collapsed;
                }
            };
        }

        storyboard.Begin(this);
    }

    /// <summary>当前是否处于展开状态（依据目标高度）。</summary>
    private bool IsPanelExpanded() =>
        DataContext is SettingsViewModel vm && vm.IsColorPanelVisible;

    /// <summary>HEX 输入框失去焦点 → 提交解析</summary>
    private void OnHexLostFocus(object sender, RoutedEventArgs e)
    {
        CommitHex();
    }

    /// <summary>HEX 输入框按回车 → 提交解析</summary>
    private void OnHexKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitHex();

            // 提交后把焦点移走，避免 Enter 之后立刻又触发一次 LostFocus
            if (sender is TextBox tb)
            {
                tb.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            }
        }
    }

    private void CommitHex()
    {
        if (DataContext is SettingsViewModel vm)
        {
            vm.CommitHexInput();
        }
    }

    /// <summary>「源码」按钮 → 用系统默认浏览器打开项目仓库</summary>
    private void OnRepositoryClick(object sender, RoutedEventArgs e)
    {
        OpenUrl((DataContext as SettingsViewModel)?.RepositoryUrl);
    }

    /// <summary>「更新」按钮 → 打开仓库的 releases 页。</summary>
    private void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        OpenUrl((DataContext as SettingsViewModel)?.ReleasesUrl);
    }

    /// <summary>「打开」按钮 → 在资源管理器里打开配置与日志所在目录。</summary>
    private void OnOpenDataRootClick(object sender, RoutedEventArgs e)
    {
        string root = Zentwik.Core.Helpers.AppDataRoot.Resolve();

        try
        {
            // 首次启动选完位置就建过目录了，这里补一次是为了「用户手动删了目录」的情况。
            System.IO.Directory.CreateDirectory(root);

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = root,
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is System.IO.IOException
                                       or UnauthorizedAccessException
                                       or System.ComponentModel.Win32Exception)
        {
            ToastService.Instance.ShowFailure($"打开数据目录失败：{ex.Message}");
        }
    }

    private static void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsView] 打开链接失败：{ex.Message}");
        }
    }
}
