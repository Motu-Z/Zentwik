using System.Windows;
using Microsoft.Win32;
using Zentwik.Core.Helpers;

namespace Zentwik.UI.Views;

/// <summary>
/// 数据位置选择窗。首次启动与运行期更换共用同一套卡片，只是标题与按钮措辞不同。
/// 关掉窗口等于「按预选值继续」，首次启动不该出现「取消了所以进不去」的死路。
/// </summary>
public partial class DataLocationWindow : Window
{
    /// <summary>用户挑的自定义目录；没挑过就是 null。</summary>
    private string? _customRoot;

    /// <summary>XAML 里的 IsChecked 会在构造期触发 Checked，那会儿字段还没就位。</summary>
    private bool _ready;

    /// <param name="preset">预选落点：首次启动给建议值，更换时给当前值。</param>
    /// <param name="changeMode">true = 运行期更换。</param>
    public DataLocationWindow(DataLocationKind preset, bool changeMode = false)
    {
        InitializeComponent();

        AppDataPathText.Text = AppDataRoot.InstallerRoot;
        ProgramPathText.Text = AppDataRoot.ProgramDirectoryRoot;
        CustomPathText.Text = "未选择目录";

        ApplyMode(changeMode);

        // 解压到 Program Files 之类的位置时，程序目录根本写不进去。
        // 预选一个用不了的选项等于把用户往墙上带，直接退回用户配置目录。
        bool programUsable = AppDataRoot.TryPrepareDirectory(AppDataRoot.ProgramDirectoryRoot, out _);

        if (preset == DataLocationKind.ProgramDirectory && programUsable)
        {
            SelectedKind = DataLocationKind.ProgramDirectory;
            OptionProgram.IsChecked = true;
        }
        else if (preset == DataLocationKind.Custom)
        {
            _customRoot = AppDataRoot.Resolve();
            CustomPathText.Text = _customRoot;
            SelectedKind = DataLocationKind.Custom;
            OptionCustom.IsChecked = true;
        }
        else
        {
            SelectedKind = DataLocationKind.AppData;
            OptionAppData.IsChecked = true;
        }

        OptionProgram.IsEnabled = programUsable;

        if (!programUsable)
        {
            // 只写「不可写」等于让用户自己猜原因，这里把最常见的那条说出来。
            ProgramHintText.Text = "当前目录不可写，多半是解压到了 Program Files 之类的受保护位置。请改选上面或下面一项。";
        }

        _ready = true;
    }

    /// <summary>用户选定的落点方式。关窗时保持预选值。</summary>
    public DataLocationKind SelectedKind { get; private set; }

    /// <summary>自定义位置时才有值。</summary>
    public string? SelectedRoot { get; private set; }

    private void ApplyMode(bool changeMode)
    {
        if (changeMode)
        {
            Title = "更改数据位置";
            HeadingText.Text = "更改数据位置";
            SubheadingText.Text = "现有配置与日志会移动到新位置，原位置不再保留副本。";
            ConfirmButtonText.Text = "移动并重启";
            FooterNoteText.Text = "移动完成后自动重启。";
            return;
        }

        Title = "数据存放位置";
        HeadingText.Text = "数据存放位置";
        SubheadingText.Text = "配置、方案与日志都会放在这里。只需要选一次，之后可以在「高级」页里更改。";
        ConfirmButtonText.Text = "开始使用";
        FooterNoteText.Text = "选定后立即生效。";
    }

    private void OnOptionChecked(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        HideError();
    }

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择数据目录",
            Multiselect = false,
        };

        if (!string.IsNullOrWhiteSpace(_customRoot))
        {
            dialog.InitialDirectory = _customRoot;
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        _customRoot = dialog.FolderName;
        CustomPathText.Text = _customRoot;

        // 点「选择」本身就是选它的意思，不用再让用户多点一次卡片。
        OptionCustom.IsChecked = true;
        HideError();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (OptionCustom.IsChecked == true)
        {
            if (string.IsNullOrWhiteSpace(_customRoot))
            {
                ShowError("还没有选择目录。点「选择…」挑一个，或改选上面两项。");
                return;
            }

            if (!AppDataRoot.TryPrepareDirectory(_customRoot, out string error))
            {
                ShowError($"这个目录无法写入：{error}");
                return;
            }

            SelectedKind = DataLocationKind.Custom;
            SelectedRoot = _customRoot;
        }
        else if (OptionProgram.IsChecked == true)
        {
            if (!AppDataRoot.TryPrepareDirectory(AppDataRoot.ProgramDirectoryRoot, out string error))
            {
                ShowError($"程序目录无法写入：{error}");
                return;
            }

            SelectedKind = DataLocationKind.ProgramDirectory;
            SelectedRoot = null;
        }
        else
        {
            if (!AppDataRoot.TryPrepareDirectory(AppDataRoot.InstallerRoot, out string error))
            {
                ShowError($"用户配置目录无法写入：{error}");
                return;
            }

            SelectedKind = DataLocationKind.AppData;
            SelectedRoot = null;
        }

        DialogResult = true;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        // 不设 DialogResult：关窗即「按预选值继续」，交给调用方处理。
        Close();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void HideError()
    {
        ErrorText.Visibility = Visibility.Collapsed;
    }
}
