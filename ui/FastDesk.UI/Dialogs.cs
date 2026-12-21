using System.Windows;
using System.Windows.Controls;
using FastDesk.Core;

namespace FastDesk.UI;

/// <summary>Small code-built dialogs (no XAML needed).</summary>
public static class Dialogs
{
    private static Window Shell(Window? owner, string title, UIElement body, out Button ok, double width = 380)
    {
        var w = new Window
        {
            Title = title,
            Owner = owner,
            Width = width,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Style = (Style)Application.Current.FindResource(typeof(Window)),
        };
        w.SourceInitialized += (_, _) => Services.WindowStyling.Apply(w);
        var okBtn = new Button { Content = L.T("확인"), IsDefault = true, MinWidth = 84, Margin = new Thickness(4) };
        var cancel = new Button { Content = L.T("취소"), IsCancel = true, MinWidth = 80, Margin = new Thickness(4) };
        okBtn.Click += (_, _) => w.DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(okBtn);
        buttons.Children.Add(cancel);
        var root = new StackPanel { Margin = new Thickness(18, 16, 18, 14) };
        root.Children.Add(body);
        root.Children.Add(buttons);
        w.Content = root;
        ok = okBtn;
        return w;
    }

    public static string? Prompt(Window? owner, string title, string label, string value, bool multiline = false)
    {
        var tb = new TextBox
        {
            Text = value,
            AcceptsReturn = multiline,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Height = multiline ? 90 : double.NaN,
            VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
        };
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 4) });
        body.Children.Add(tb);
        var w = Shell(owner, title, body, out _);
        w.Loaded += (_, _) => { tb.Focus(); tb.SelectAll(); };
        return w.ShowDialog() == true ? tb.Text : null;
    }

    public static int? PromptInt(Window? owner, string title, string label, int value, int min = 1)
    {
        var s = Prompt(owner, title, label, value.ToString());
        return int.TryParse(s, out var n) && n >= min ? n : null;
    }

    /// <summary>Returns (cancelled=false, numbering or null to remove).</summary>
    public static (bool Ok, PageNumbering? Value) PageNumbering(Window? owner, PageNumbering? current)
    {
        var cur = current ?? new PageNumbering();
        var pos = new ComboBox { ItemsSource = new[] { "bottom_center", "bottom_right", "bottom_left", "top_center", "top_right", "top_left" }, SelectedItem = cur.Position };
        var fmt = new ComboBox { IsEditable = true, ItemsSource = new[] { "{n}", "- {n} -", "{n} / {total}", "Page {n}", "{n} 페이지" }, Text = cur.Format };
        var start = new TextBox { Text = cur.Start.ToString() };
        var skip = new TextBox { Text = cur.SkipFirst.ToString() };
        var size = new TextBox { Text = cur.FontSize.ToString() };
        var enabled = new CheckBox { Content = L.T("페이지 번호 표시"), IsChecked = current is not null, Margin = new Thickness(0, 0, 0, 6) };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        void Row(string l, Control c)
        {
            int r = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var t = new TextBlock { Text = l, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 6, 3) };
            Grid.SetRow(t, r);
            Grid.SetRow(c, r);
            Grid.SetColumn(c, 1);
            c.Margin = new Thickness(0, 3, 0, 3);
            grid.Children.Add(t);
            grid.Children.Add(c);
        }
        Row(L.T("위치"), pos);
        Row(L.T("서식"), fmt);
        Row(L.T("시작 번호"), start);
        Row(L.T("앞 페이지 건너뛰기"), skip);
        Row(L.T("글자 크기(pt)"), size);
        var body = new StackPanel();
        body.Children.Add(enabled);
        body.Children.Add(grid);
        var w = Shell(owner, L.T("페이지 번호"), body, out _);
        if (w.ShowDialog() != true) return (false, null);
        if (enabled.IsChecked != true) return (true, null);
        return (true, new PageNumbering
        {
            Position = (string)pos.SelectedItem,
            Format = string.IsNullOrWhiteSpace(fmt.Text) ? "{n}" : fmt.Text,
            Start = long.TryParse(start.Text, out var s) ? s : 1,
            SkipFirst = long.TryParse(skip.Text, out var k) ? Math.Max(0, k) : 0,
            FontSize = double.TryParse(size.Text, out var f) ? Math.Clamp(f, 4, 72) : 10,
            Margin = cur.Margin,
            Color = cur.Color,
        });
    }

    public static long? ChooseFolder(Window? owner, IEnumerable<Folder> folders, string? title = null)
    {
        var list = new ListBox { Height = 240, DisplayMemberPath = "Name", ItemsSource = folders.Where(f => f.Kind is "workspace" or "user" or "inbox").ToList() };
        var w = Shell(owner, title ?? L.T("폴더 선택"), list, out _);
        return w.ShowDialog() == true && list.SelectedItem is Folder f ? f.Id : null;
    }
}
