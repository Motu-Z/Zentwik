using System;
using System.Diagnostics;
using Zentwik.Core.Helpers;
using Zentwik.UI.Views;

namespace Zentwik.UI.Services;

/// <summary>
/// 首次启动问一次数据位置。必须跑在读任何配置之前 ——
/// 一旦有服务按默认根目录开了日志、写了 ui.json，用户再选别的目录就把数据劈成了两半。
/// </summary>
internal static class DataLocationGate
{
    public static void EnsureDecided()
    {
        if (AppDataRoot.IsDecided)
        {
            return;
        }

        try
        {
            // 弹窗要取主题令牌，字典得先挂上。此刻根目录还没定，外观回灌放在 Commit 之后。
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
            // 询问环节出问题不该让程序起不来。
            Debug.WriteLine($"[DataLocation] 询问失败，回退安装位置：{ex.Message}");
            AppDataRoot.Commit(DataLocationKind.AppData, null);
        }
    }
}
