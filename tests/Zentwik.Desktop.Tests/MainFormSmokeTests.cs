using Zentwik.Core;
using Zentwik.Core.Plans;
using Zentwik.Core.State;
using Zentwik.Core.Scenes;
using Zentwik.Core.Power;
using Zentwik.Core.Processes;
using Zentwik.Core.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using Xunit;
using Zentwik.Desktop.ViewModels;
using Zentwik.Localization;

namespace Zentwik.Desktop.Tests;

/// <summary>
/// 裸控件外壳的冒烟测试：能在 STA 线程里建出窗口、七个页签齐全、交互控件都有可读文案。
///
/// 这一版 UI 没有设计系统可测，能测的就是「结构没塌」和「点了有东西」。
/// </summary>
public sealed class MainFormSmokeTests
{
    [Fact]
    public void Form_Builds_Seven_Tabs_With_Labelled_Controls()
    {
        var failure = RunOnStaThread(() =>
        {
            var catalog = LocalizationCatalog.CreateDefault();
            var viewModel = new MainViewModel(catalog);
            using var form = new MainForm(viewModel, catalog, autoConnect: false);

            var tabs = Descendants<TabControl>(form).Single();
            Assert.Equal(7, tabs.TabPages.Count);

            var pages = tabs.TabPages.Cast<TabPage>().ToList();
            Assert.Equal(["监控", "调校", "进程", "电源", "场景", "日志", "设置"], pages.Select(p => p.Text).ToArray());
            Assert.All(pages, page => Assert.False(string.IsNullOrWhiteSpace(page.Text)));

            var buttons = Descendants<Button>(form).ToList();
            Assert.NotEmpty(buttons);
            Assert.All(buttons, button => Assert.False(string.IsNullOrWhiteSpace(button.Text)));

            var grids = Descendants<DataGridView>(form).ToList();
            Assert.Equal(11, grids.Count);
            Assert.All(grids, grid => Assert.True(grid.Columns.Count > 0));
        });

        Assert.Null(failure);
    }

    [Fact]
    public void Form_Has_No_Theme_Or_Accent_Surface_And_Single_Language()
    {
        var failure = RunOnStaThread(() =>
        {
            var catalog = LocalizationCatalog.CreateDefault();
            var viewModel = new MainViewModel(catalog);
            using var form = new MainForm(viewModel, catalog, autoConnect: false);

            var tabs = Descendants<TabControl>(form).Single();
            Assert.Contains(tabs.TabPages.Cast<TabPage>(), page => page.Text == "设置");

            Assert.Single(LocalizationCatalog.SupportedCultures);
            Assert.Equal("zh-CN", LocalizationCatalog.SupportedCultures[0]);

            var combos = Descendants<ComboBox>(form).ToList();
            var language = combos.Single(combo => combo.Items.Contains("zh-CN"));
            Assert.Single(language.Items);

            // 窗口用系统默认色，不设自定义底色。
            Assert.Equal(SystemColors.Control, form.BackColor);
        });

        Assert.Null(failure);
    }

    [Fact]
    public void Culture_Change_Retranslates_Tab_Headers()
    {
        var failure = RunOnStaThread(() =>
        {
            var catalog = LocalizationCatalog.CreateDefault();
            var viewModel = new MainViewModel(catalog);
            using var form = new MainForm(viewModel, catalog, autoConnect: false);

            var tabs = Descendants<TabControl>(form).Single();

            catalog.CurrentCulture = "en-US";
            Application.DoEvents();
            var english = tabs.TabPages[0].Text;

            catalog.CurrentCulture = "zh-CN";
            Application.DoEvents();
            var chinese = tabs.TabPages[0].Text;

            Assert.NotEqual(english, chinese);
            Assert.False(string.IsNullOrWhiteSpace(chinese));
        });

        Assert.Null(failure);
    }

    /// <summary>
    /// 「归零」只改面板值、不写硬件。这里在真实控件树上走一遍，
    /// 钉住两条：值确实归零，且布局不会因为 AutoSize 容器互相求解而卡死。
    /// </summary>
    [Fact]
    public void Zero_Offsets_On_Built_Form_Returns_Without_Layout_Loop()
    {
        var failure = RunOnStaThread(() =>
        {
            var catalog = LocalizationCatalog.CreateDefault();
            var viewModel = new MainViewModel(catalog);
            using var form = new MainForm(viewModel, catalog, autoConnect: false);

            for (var core = 0; core < 8; core++)
            {
                viewModel.CoreOffsets.Add(new CoreOffsetRow(core, -10, core / 4));
            }

            form.Show();
            Application.DoEvents();

            var shift = typeof(MainForm).GetMethod("ShiftDirectOffsets", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(shift);
            shift.Invoke(form, [null]);
            Application.DoEvents();

            Assert.Equal(0, viewModel.PlanCoreOffset(0));
            Assert.Equal(0, viewModel.PlanCoreOffset(7));
            form.Hide();
        });

        Assert.Null(failure);
    }

    private static IEnumerable<T> Descendants<T>(Control root) where T : Control
    {
        foreach (Control child in root.Controls)
        {
            if (child is T typed)
            {
                yield return typed;
            }

            foreach (var nested in Descendants<T>(child))
            {
                yield return nested;
            }
        }
    }

    private static Exception? RunOnStaThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(30)))
        {
            return new TimeoutException("STA 线程 30 秒未返回：布局或事件处理里出现死循环。");
        }

        return failure;
    }
}
