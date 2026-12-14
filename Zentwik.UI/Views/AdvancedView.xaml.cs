using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Zentwik.Core.Helpers;
using Zentwik.UI.Services;
using Zentwik.UI.ViewModels;

namespace Zentwik.UI.Views;

/// <summary>高级页。独立 UserControl（不是 PlaceholderView 的子类）—— 需要自己的 XAML 布局。</summary>
public partial class AdvancedView : UserControl
{
    public AdvancedView()
    {
        InitializeComponent();

        // 连续异常启动次数只有后台知道，进页时问一次。
        Loaded += async (_, _) =>
        {
            if (DataContext is AdvancedViewModel vm)
                await vm.RefreshBootGuardAsync();
        };
    }

    private void OnOpenDataRootClick(object sender, RoutedEventArgs e)
    {
        string root = DataLocationMover.CurrentRoot;

        try
        {
            // 补建一次：用户可能手动删过目录。
            Directory.CreateDirectory(root);

            Process.Start(new ProcessStartInfo
            {
                FileName = root,
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException
                                       or System.ComponentModel.Win32Exception)
        {
            ToastService.Instance.ShowFailure($"打开数据目录失败：{ex.Message}");
        }
    }

    private void OnChangeDataRootClick(object sender, RoutedEventArgs e)
    {
        var dialog = new DataLocationWindow(AppDataRoot.Kind, changeMode: true)
        {
            Owner = Window.GetWindow(this),
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        if (!DataLocationMover.TryApply(dialog.SelectedKind, dialog.SelectedRoot, out bool changed, out string error))
        {
            ToastService.Instance.ShowFailure(error);
            return;
        }

        if (!changed)
        {
            ToastService.Instance.Show("位置没有变化。");
            return;
        }

        DataLocationMover.Restart();
    }
}
