using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FastDesk.Core;
using FastDesk.UI.Services;
using Microsoft.Win32;

namespace FastDesk.UI;

/// <summary>공유: collaborators, sending/receiving documents, 받은 문서 / 보낸 문서.</summary>
public partial class MainWindow
{
    private bool InReceived => _view == ViewKind.Folder && _sys is not null && _folderId == _sys.Received;

    /// <summary>Another start of FastDesk handed us files: show the window.</summary>
    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void StartSharing()
    {
        if (GetSetting("share.enabled") == "false") return;
        try { _core.Call<int>("share.start", new { discovery = true }); }
        catch (CoreException ex) { Status(L.T("공유를 시작할 수 없습니다: ") + ex.Message, error: true); }
    }

    private ShareWindow.Host ShareHost => new(
        SelectedIds,
        ShowSharedDoc,
        (docs, to) => SendDocs(docs, to));

    private void ShowShare(string tab = "collab") => ShareWindow.ShowFor(this, _core, ShareHost, tab);

    private void Collaborators_Click(object s, RoutedEventArgs e) => ShowShare();

    // ------------------------------------------------------------------ chat

    private ChatWindow.Host ChatHost => new(SelectedIds, ShowSharedDoc, ImportForChat, () => ShowShare());

    private void ShowChat(long? with = null, bool activate = true) => ChatWindow.ShowFor(this, _core, ChatHost, with, activate);

    private void Chat_Click(object s, RoutedEventArgs e) => ShowChat();

    /// <summary>Files attached in a chat become documents on the 작업 공간 first, then they are sent.</summary>
    private async Task<long[]> ImportForChat(string[] files)
    {
        ImportResult? r = null;
        await TryAsync(async () => r = await _core.CallAsync<ImportResult>("import.files", new { paths = files, folder = _sys.Workspace }),
            L.F("{0}개 파일 가져오는 중…", files.Length));
        if (r is null) return Array.Empty<long>();
        if (_view == ViewKind.Folder && _folderId == _sys.Workspace) ReloadDocs();
        return r.Ids.ToArray();
    }
    private void InviteByMail_Click(object s, RoutedEventArgs e) => ShareWindow.InviteByMail(this, _core);
    private void RedeemCode_Click(object s, RoutedEventArgs e) => ShareWindow.RedeemCode(this, _core);
    private void ShareHistoryIn_Click(object s, RoutedEventArgs e) => ShowShare("in");
    private void ShareHistoryOut_Click(object s, RoutedEventArgs e) => ShowShare("out");
    private void Send_Click(object s, RoutedEventArgs e) => SendDocs(SelectedIds(), null);

    private void OpenShareFile_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Filter = L.T("FastDesk 공유 파일|*.fdshare|모든 파일|*.*") };
        if (dlg.ShowDialog(this) == true) ImportShareFiles(dlg.FileNames);
    }

    private void SendDocs(long[] ids, long? to)
    {
        var docs = new List<DeskDocument>();
        foreach (var id in ids)
            try { docs.Add(_core.Document(id)); } catch (CoreException) { }
        int n = SendDialog.Show(this, _core, docs, to, () => ShowShare());
        if (n == 0) return;
        Status(L.F("{0}건을 보냈습니다 · 사본은 [보낸 문서]에 보관됩니다.", n));
        BuildTree();
    }

    private long? SenderOf(long doc)
    {
        try { return _core.Call<List<ShareItem>>("share.items", new { direction = "in" }).FirstOrDefault(i => i.DocId == doc)?.CollaboratorId; }
        catch (CoreException) { return null; }
    }

    /// <summary>Jump to a shared document on its desk (received, sent or wherever it was moved).</summary>
    private void ShowSharedDoc(long id)
    {
        DeskDocument d;
        try { d = _core.Document(id); }
        catch (CoreException) { Status(L.T("문서가 삭제되었거나 휴지통을 비웠습니다."), error: true); return; }
        if (d.FolderId is not { } folder) { Status(L.T("이 문서는 묶음 안에 들어 있습니다."), error: true); return; }
        Activate();
        if (!SelectTreeTag(("folder", folder)))
        {
            _view = ViewKind.Folder;
            _folderId = folder;
            ReloadDocs(keepSelection: false);
        }
        Desk.Select(new[] { id });
        MarkRead(new[] { id });
    }

    private void MarkRead(IEnumerable<long> ids)
    {
        if (!InReceived) return;
        bool any = false;
        foreach (var id in ids)
            try { any |= _core.Call<bool>("share.mark_doc_read", new { id }); } catch (CoreException) { }
        if (any) BuildTree();
    }

    private int UnreadShares()
    {
        try { return _core.Call<int>("share.unread"); }
        catch (CoreException) { return 0; }
    }

    private async void ImportShareFiles(IEnumerable<string> files)
    {
        int ok = 0;
        long? last = null;
        foreach (var f in files)
        {
            try
            {
                var it = await _core.CallAsync<ShareItem>("share.import_file", new { path = f });
                ok++;
                last = it.DocId;
            }
            catch (CoreException ex) { MessageBox.Show(this, $"{System.IO.Path.GetFileName(f)}\n\n{ex.Message}", "FastDesk"); }
        }
        if (ok == 0) return;
        BuildTree();
        if (last is { } d) ShowSharedDoc(d);
        Status(L.F("공유 파일 {0}개를 열었습니다 → [받은 문서]", ok));
    }

    private void OnShareEvent(CoreEvent e)
    {
        switch (e.What)
        {
            case "invite":
                Status(L.F("{0}님이 협업 초대를 보냈습니다.", e.Name));
                FlashTaskbar();
                Dispatcher.BeginInvoke(() => AskInvite(e.Id ?? 0));
                break;
            case "paired":
                Status(L.F("{0}님이 초대를 수락했습니다. 이제 서로 문서를 주고받을 수 있습니다.", e.Name));
                FlashTaskbar();
                break;
            case "declined":
                Status(L.F("{0}님이 초대를 거절했습니다.", e.Name));
                break;
            case "received":
                Status(L.F("문서 도착: {0} — 보낸 사람 {1} → [받은 문서]", e.Name, e.From));
                FlashTaskbar();
                BuildTree();
                if (InReceived) ReloadDocs();
                break;
            case "delivered":
                Status(L.F("전송 완료: {0} → {1}", e.Name, e.From));
                break;
            case "failed":
                Status(L.F("{0}님이 지금 연결되어 있지 않습니다. “{1}”은(는) 연결되면 자동으로 전송됩니다.", e.From, e.Name));
                break;
            case "chat":
                if (ChatWindow.IsShowing(e.Id ?? 0)) break;
                Status(L.F("💬 {0}: {1}", e.From, e.Name));
                FlashTaskbar();
                // like a messenger: the conversation pops up (without taking the keyboard away)
                if (!ChatWindow.IsOpen) ShowChat(e.Id, activate: false);
                break;
        }
    }

    private bool _asking;

    /// <summary>An invite arrived over the network: ask right away (수락 / 거절 / 나중에).</summary>
    private void AskInvite(long id)
    {
        if (_asking) return;
        Collaborator? c;
        try { c = _core.Call<List<Collaborator>>("share.collaborators").FirstOrDefault(x => x.Id == id && x.Status == "pending"); }
        catch (CoreException) { return; }
        if (c is null) return;
        _asking = true;
        try
        {
            var msg = L.F("{0}님{1}이 같은 네트워크에서 협업 초대를 보냈습니다.", c.Display, c.Email.Length > 0 ? $" ({c.Email})" : "")
                      + (c.Message.Length > 0 ? "\n\n“" + c.Message + "”" : "")
                      + "\n\n" + L.T("수락하면 서로 문서를 보내고 받을 수 있습니다.\n[예] 수락 · [아니요] 거절 · [취소] 나중에 (공유 창에서)");
            switch (MessageBox.Show(this, msg, L.T("협업 초대"), MessageBoxButton.YesNoCancel, MessageBoxImage.Question))
            {
                case MessageBoxResult.Yes: ShareWindow.Accept(this, _core, c); break;
                case MessageBoxResult.No:
                    try { _core.Do("share.remove", new { id = c.Id }); } catch (CoreException) { }
                    break;
            }
        }
        finally { _asking = false; }
    }

    /// <summary>The 공유 section of the folder tree.</summary>
    private TreeViewItem ShareNode(Func<string, object, string, string?, TreeViewItem> node)
    {
        int unread = UnreadShares();
        int pending = 0;
        try { pending = _core.Call<List<Collaborator>>("share.collaborators").Count(c => c.Status == "pending"); } catch (CoreException) { }
        var root = node(L.T("공유"), ("none", 0L), "", null);
        root.Items.Add(node(L.T("받은 문서"), ("folder", _sys.Received), "", unread > 0 ? unread.ToString() : null));
        root.Items.Add(node(L.T("보낸 문서"), ("folder", _sys.Sent), "", null));
        var people = node(L.T("협업자"), ("collab", 0L), "", pending > 0 ? "!" : null);
        people.PreviewMouseLeftButtonUp += (_, e) => { e.Handled = true; ShowShare(); };
        people.KeyDown += (_, e) => { if (e.Key == Key.Enter) ShowShare(); };
        root.Items.Add(people);
        AddRemoteNodes(root, node);
        return root;
    }

    /// <summary>"보내기" items for the card context menu.</summary>
    private void AddShareMenu(ContextMenu m, DeskDocument doc)
    {
        var send = new MenuItem { Header = L.T("보내기"), Icon = MenuIcon("\uE724") };
        List<Collaborator> active = new();
        try { active = _core.Call<List<Collaborator>>("share.collaborators").Where(c => c.Status == "active").ToList(); } catch (CoreException) { }
        foreach (var c in active.Take(12))
        {
            var mi = new MenuItem { Header = c.Display + (c.Online ? "  ●" : "") };
            var id = c.Id;
            mi.Click += (_, _) => SendDocs(SelectedIds(), id);
            send.Items.Add(mi);
        }
        if (active.Count > 0) send.Items.Add(new Separator());
        var more = new MenuItem { Header = active.Count > 0 ? L.T("보내기 옵션…") : L.T("협업자에게 보내기…") };
        more.Click += (_, _) => SendDocs(SelectedIds(), null);
        send.Items.Add(more);
        var manage = new MenuItem { Header = L.T("협업자 관리…") };
        manage.Click += Collaborators_Click;
        send.Items.Add(manage);
        m.Items.Add(send);
        if (InReceived && SenderOf(doc.Id) is { } from)
        {
            var reply = new MenuItem { Header = L.T("보낸 사람에게 회신…"), Icon = MenuIcon("\uE8CA") };
            reply.Click += (_, _) => SendDocs(SelectedIds(), from);
            m.Items.Add(reply);
        }
    }
}
