using System;
using System.Diagnostics;
using Zentwik.Core.Helpers;
using Zentwik.UI.Views;

namespace Zentwik.UI.Services;

/// <summary>
/// 首次启动把「配置与日志放在哪里」问出来。
/// <para>
/// 必须跑在读任何配置之前：一旦有服务按默认根目录开了日志、写了 ui.json，
/// 用户再选别的目录，数据就分成两半了 —— 一半在旧位置，一半在新位置。
/// </para>
/// </summary>
internal static class DataLocationGate
{
    /// <summary>没问过就问一次；问过或已有旧数据则什么都不做。</summary>
    public static void EnsureDecided()
    {
        if (AppDataRoot.IsDecided)
        {
            return;
        }

        try
        {
            // 弹窗要取主题令牌，字典得先挂上。
            // 此刻根目录还没定，这次 Initialize 读不到外观文件，Commit 之后再补一次回灌。
            AppThemeService.Instance.Initialize();

            var dialog = new DataLocationWindow(AppDataRoot.SuggestedKind);
            dialog.ShowDialog();

            if (!AppDataRoot.Commit(dialog.SelectedKind, dialog.SelectedRoot))
            {
                Debug.WriteLine("[DataLocation] 选择没能落盘：本次仍按选择走，下次启动会再问一遍。");
            }

            AppThemeService.Instance.EnablePersistenceAndRestore();
        }
        catch (Exception ex)
        {
            // 询问环节本身出问题不该让程序起不来：按安装位置继续，也就是旧版本的行为。
            Debug.WriteLine($"[DataLocation] 询问失败，回退安装位置：{ex.Message}");
            AppDataRoot.Commit(DataLocationKind.AppData, null);
        }
    }
}
