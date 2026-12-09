using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Sync.Core.Account;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;
using static CS2Sync.App.Loc;

namespace CS2Sync.App;

/// <summary>秘钥箱:登录云账号后可见,内容端到端加密;列表里默认遮住内容,复制无需先显示。</summary>
public partial class MainWindow
{
    sealed record NoteRow(long Id, string Display, FontFamily DisplayFont, string Meta, SymbolRegular RevealIcon, string RevealTip);

    List<CloudNote> _notes = [];
    readonly HashSet<long> _revealed = [];

    void RenderNotes()
    {
        var mono = (FontFamily)FindResource("MonoFont");
        NotesList.ItemsSource = _notes.Select(n =>
        {
            var shown = _revealed.Contains(n.Id);
            var lines = n.Content.Split('\n').Length;
            string display = n.Broken ? L("⚠ 无法解密") : shown ? n.Content : "••••••••••••";
            var meta = F("更新于 {0}", n.UpdatedLocal.ToString("yyyy-MM-dd HH:mm")) + (lines > 1 && !shown ? " · " + F("{0} 行", lines) : "");
            return new NoteRow(n.Id, display, mono, meta, shown ? SymbolRegular.EyeOff24 : SymbolRegular.Eye24, shown ? L("隐藏") : L("显示"));
        }).ToList();
        NotesEmpty.Visibility = _notes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    async Task LoadNotesAsync()
    {
        if (!CloudActive) return;
        try
        {
            using var client = NewAccountClient();
            _notes = await client.ListNotesAsync(DataKey, CancellationToken.None);
            RenderNotes();
        }
        catch (AccountException e) when (e.Unauthorized)
        {
            HandleUnauthorized();
        }
        catch (Exception e) when (e is AccountException or HttpRequestException or TaskCanceledException)
        {
            Toast(F("读取秘钥箱失败：{0}", e.Message), AlertKind.Warning);
        }
    }

    CloudNote? NoteOf(object sender) => sender is Button { Tag: long id } ? _notes.FirstOrDefault(n => n.Id == id) : null;

    async void BtnNotesRefresh_Click(object sender, RoutedEventArgs e) => await LoadNotesAsync();

    void BtnNoteReveal_Click(object sender, RoutedEventArgs e)
    {
        if (NoteOf(sender) is not { } n) return;
        if (!_revealed.Remove(n.Id)) _revealed.Add(n.Id);
        RenderNotes();
    }

    void BtnNoteRowCopy_Click(object sender, RoutedEventArgs e)
    {
        if (NoteOf(sender) is not { Broken: false } n || n.Content.Length == 0) return;
        Clipboard.SetText(n.Content);
        Toast(L("已复制"));
    }

    /// <summary>新建 / 编辑都用弹框:一个多行输入框。返回 null 表示取消。</summary>
    async Task<string?> EditNoteDialogAsync(string title, string initial)
    {
        var box = new TextBox
        {
            Text = initial, AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.Wrap, Height = 180,
            VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(10, 8, 10, 8), FontFamily = (FontFamily)FindResource("MonoFont"), FontSize = 13,
        };
        Dispatcher.BeginInvoke(() =>
        {
            box.Focus();
            box.CaretIndex = box.Text.Length;
        }, System.Windows.Threading.DispatcherPriority.Input);
        var r = await AlertAsync(title, L("内容在本机加密后才上传，服务器看不到。"), [L("取消"), L("保存")], primary: 1, cancel: 0,
            kind: AlertKind.Info, extra: box, width: 460);
        return r == 1 ? box.Text : null;
    }

    async Task SaveNoteAsync(CloudNote draft)
    {
        try
        {
            using var client = NewAccountClient();
            await client.SaveNoteAsync(draft, DataKey, CancellationToken.None);
            Toast(L("已保存"));
        }
        catch (AccountException ex) when (ex.Code == "conflict")
        {
            await NotifyAsync(L("内容已在其他设备修改"), L("这一条在另一台电脑上改过了，已为你载入最新内容，请重新编辑。"), AlertKind.Warning);
        }
        catch (AccountException ex) when (ex.Unauthorized)
        {
            HandleUnauthorized();
            return;
        }
        catch (Exception ex) when (ex is AccountException or HttpRequestException or TaskCanceledException)
        {
            await NotifyAsync(L("保存失败"), ex.Message, AlertKind.Error);
        }
        await LoadNotesAsync();
    }

    async void BtnNoteNew_Click(object sender, RoutedEventArgs e)
    {
        if (await EditNoteDialogAsync(L("新建"), "") is not { } text) return;
        if (text.Trim().Length == 0)
        {
            Toast(L("内容是空的"), AlertKind.Warning);
            return;
        }
        await SaveNoteAsync(new CloudNote(0, 0, "", text));
    }

    async void BtnNoteEdit_Click(object sender, RoutedEventArgs e)
    {
        if (NoteOf(sender) is not { Broken: false } n) return;
        if (await EditNoteDialogAsync(L("编辑"), n.Content) is not { } text || text == n.Content) return;
        if (text.Trim().Length == 0)
        {
            Toast(L("内容是空的"), AlertKind.Warning);
            return;
        }
        await SaveNoteAsync(n with { Title = "", Content = text });
    }

    async void BtnNoteDelete_Click(object sender, RoutedEventArgs e)
    {
        if (NoteOf(sender) is not { } n || !await ConfirmAsync(L("删除这一条？"), L("删除后无法找回。"), L("删除"), AlertKind.Warning)) return;
        try
        {
            using var client = NewAccountClient();
            await client.DeleteNoteAsync(n.Id, CancellationToken.None);
            _revealed.Remove(n.Id);
            Toast(L("已删除"));
            await LoadNotesAsync();
        }
        catch (Exception ex) when (ex is AccountException or HttpRequestException or TaskCanceledException)
        {
            await NotifyAsync(L("删除失败"), ex.Message, AlertKind.Error);
        }
    }

    /// <summary>CI 截图用:不连服务器,填几条演示数据(第一条展开)。</summary>
    void ShowDemoNotes()
    {
        NavNotes.Visibility = Visibility.Visible;
        var t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _notes =
        [
            new CloudNote(1, t, "", "WiFi：MyHome-5G\n密码：correct-horse-battery"),
            new CloudNote(2, t - 3_600_000, "", "R2 Access Key：AKIA…EXAMPLE"),
            new CloudNote(3, t - 86_400_000, "", "Paradox 账号 me@example.com"),
        ];
        _revealed.Clear();
        _revealed.Add(1);
        RenderNotes();
    }
}
