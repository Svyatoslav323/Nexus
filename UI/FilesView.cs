using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.VisualBasic.FileIO;
namespace Nexus;

public class FilesView : DockPanel
{
    record Item(string Full, bool Folder);
    readonly TreeView tree = new() { Width = 250, Background = System.Windows.Media.Brushes.Transparent, BorderThickness = new Thickness(0), AllowDrop = true };
    readonly TextBox search = new() { ToolTip = "Пошук файлу за назвою (Esc — очистити)" };
    readonly CheckBox hidden = new() { Content = "Приховані", IsChecked = true, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly TextBox preview = new() { IsReadOnly = true, AcceptsReturn = true, FontFamily = new("Cascadia Mono, Consolas"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 160, Margin = new Thickness(12, 6, 0, 0), Visibility = Visibility.Collapsed };
    readonly EditorView editor = new() { Margin = new Thickness(12, 0, 0, 0) };
    public EditorView Editor => editor;
    readonly TextBlock where = new() { Margin = new Thickness(0, 0, 0, 8), Foreground = (System.Windows.Media.Brush)Application.Current.Resources["TextMuted"] };
    readonly HashSet<string> expanded = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string, string> status = new(StringComparer.OrdinalIgnoreCase);
    string root = "";
    (string Path, bool Move)? clip;
    Point dragFrom;
    int fillId;
    public Action<string>? Edit;

    public FilesView()
    {
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        SetDock(hidden, Dock.Right); top.Children.Add(hidden);
        search.SetResourceReference(StyleProperty, "SearchFieldTextBox");
        search.SetResourceReference(Control.BackgroundProperty, "SurfaceRaised");
        search.Height = 40; search.Padding = new Thickness(0); search.Margin = new Thickness(0);
        var icon = new System.Windows.Shapes.Path { Data = System.Windows.Media.Geometry.Parse("M6,0 A6,6 0 1 1 5.9,0 M10.5,10.5 L15,15"), StrokeThickness = 1.6, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(15, 0, 0, 0), IsHitTestVisible = false };
        icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextMuted");
        var placeholder = new TextBlock { Text = "Пошук файлів", Margin = new Thickness(44, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Opacity = .55, IsHitTestVisible = false };
        top.Children.Add(new Grid { Children = { search, icon, placeholder } });
        // Results follow the typing, after a short pause so large repositories are not scanned on every key.
        var typing = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        typing.Tick += (_, _) => { typing.Stop(); if (root.Length > 0) Fill(); };
        search.TextChanged += (_, _) =>
        {
            placeholder.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            typing.Stop(); typing.Start();
        };
        SetDock(top, Dock.Top); SetDock(where, Dock.Top); SetDock(tree, Dock.Left);
        Children.Add(top); Children.Add(where); Children.Add(tree);
        var grip = new System.Windows.Controls.Primitives.Thumb { Width = 6, Opacity = 0, Cursor = Cursors.SizeWE, Margin = new Thickness(3, 0, 0, 0) };
        grip.DragDelta += (_, e) => tree.Width = Math.Clamp(tree.Width + e.HorizontalChange, 160, 600);
        SetDock(grip, Dock.Left); Children.Add(grip); SetDock(preview, Dock.Bottom); Children.Add(preview); Children.Add(editor);
        search.KeyDown += (_, e) => { if (e.Key == Key.Enter) Fill(); else if (e.Key == Key.Escape) search.Text = ""; };
        hidden.Click += (_, _) => Fill();
        tree.SelectedItemChanged += (_, _) => preview.Text = "";
        preview.TextChanged += (_, _) => preview.Visibility = preview.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        tree.MouseDoubleClick += (_, _) => { if (Sel is { Folder: false } i) editor.Open(i.Full); };
        tree.PreviewMouseRightButtonDown += (_, e) => { if (Node(e.OriginalSource) is { } n) n.IsSelected = true; };
        tree.KeyDown += (_, e) =>
        {
            var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
            Action? a = e.Key switch
            {
                Key.Enter => () => { if (Sel is { Folder: false } i) editor.Open(i.Full); },
                Key.Delete => Delete, Key.F2 => Rename,
                Key.C when ctrl => () => Take(false), Key.X when ctrl => () => Take(true), Key.V when ctrl => Paste,
                _ => null
            };
            if (a != null) { e.Handled = true; Safe(a); }
        };
        tree.PreviewMouseLeftButtonDown += (_, e) => dragFrom = e.GetPosition(tree);
        tree.MouseMove += (_, e) =>
        {
            var d = e.GetPosition(tree) - dragFrom;
            if (e.LeftButton == MouseButtonState.Pressed && d.Length > 8 && Node(e.OriginalSource)?.Tag is Item i)
                DragDrop.DoDragDrop(tree, new DataObject("nexus.path", i.Full), DragDropEffects.Move);
        };
        tree.Drop += (_, e) => Safe(() =>
        {
            var target = Folder(Node(e.OriginalSource)?.Tag as Item);
            if (e.Data.GetData("nexus.path") is string own) FileOps.Transfer(root, own, target, true);
            else if (e.Data.GetData(DataFormats.FileDrop) is string[] outside)
                foreach (var f in outside) FileOps.Transfer(root, f, target, false);
            else return;
            Show(root);
        });

        var menu = new ContextMenu();
        void Add(string title, Action a)
        {
            var m = new MenuItem { Header = title };
            m.Click += (_, _) => Safe(a);
            menu.Items.Add(m);
        }
        Add("Відкрити в редакторі", () => { if (Sel is { } i) editor.Open(i.Full); });
        Add("Зовнішній редактор", () => { if (Sel is { } i) Edit?.Invoke(i.Full); });
        Add("Відкрити у Windows", () =>
        {
            if (Sel is { } i && Dialog.Confirm(Window.GetWindow(this), "Відкрити у Windows?", i.Full, "Відкрити"))
                Process.Start(new ProcessStartInfo(i.Full) { UseShellExecute = true });
        });
        Add("Новий файл…", () => { if (Ask("Назва файлу") is { } n) { using (new FileStream(New(n), FileMode.CreateNew)) { } Show(root); } });
        Add("Нова папка…", () => { if (Ask("Назва папки") is { } n) { Directory.CreateDirectory(New(n)); Show(root); } });
        Add("Копіювати", () => Take(false));
        Add("Вирізати", () => Take(true));
        Add("Вставити", Paste);
        Add("Перейменувати…", Rename);
        Add("Видалити в кошик", Delete);
        Add("Копіювати шлях", () => Clipboard.SetText(Sel?.Full ?? root));
        Add("Історія файлу", async () => { if (Sel is { } i) preview.Text = (await Git.Read(root, "--literal-pathspecs", "log", "--date=short", "--format=%h  %ad  %an  %s", "--", i.Full)).Text; });
        tree.ContextMenu = menu;
        Localization.Apply(this);
    }

    Item? Sel => (tree.SelectedItem as TreeViewItem)?.Tag as Item;
    string Folder(Item? i) => i == null ? root : i.Folder ? i.Full : Path.GetDirectoryName(i.Full)!;
    string New(string name) => FileOps.Guard(root, Path.Combine(FileOps.Guard(root, Folder(Sel), true), name));
    void Take(bool move) { if (Sel is { } i) clip = (i.Full, move); }

    void Paste()
    {
        if (clip is not { } c) return;
        FileOps.Transfer(root, c.Path, Folder(Sel), c.Move);
        if (c.Move) clip = null;
        Show(root);
    }

    void Rename()
    {
        if (Sel is not { } i || Ask("Нова назва", Path.GetFileName(i.Full)) is not { } n) return;
        var from = FileOps.Guard(root, i.Full);
        var to = FileOps.Guard(root, Path.Combine(Path.GetDirectoryName(from)!, n));
        if (i.Folder) Directory.Move(from, to); else File.Move(from, to);
        Show(root);
    }

    void Safe(Action a)
    {
        try { a(); } catch (Exception ex) { preview.Text = ex.Message; }
    }

    static TreeViewItem? Node(object source)
    {
        var d = source as DependencyObject;
        while (d != null && d is not TreeViewItem)
            d = d is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as TreeViewItem;
    }

    public async void Show(string repo)
    {
        var full = Path.GetFullPath(repo);
        if (full != root) { root = full; editor.Root = full; search.Text = ""; preview.Text = ""; expanded.Clear(); clip = null; tree.Items.Clear(); }
        var result = await GitStatus.Read(full);
        if (full != root) return;
        status = new(StringComparer.OrdinalIgnoreCase);
        foreach (var f in result.Files)
            status[Path.GetFullPath(Path.Combine(root, f.Path))] = f.Xy.Trim();
        Fill();
    }

    async void Fill()
    {
        var id = ++fillId;
        var q = search.Text.Trim();
        var showHidden = hidden.IsChecked == true;
        where.Text = Path.GetFileName(root);
        try
        {
            var found = await System.Threading.Tasks.Task.Run(() => List(root, q, showHidden));
            if (id != fillId) return;
            tree.Items.Clear();
            foreach (var f in found) tree.Items.Add(Make(f, q.Length > 0));
        }
        catch (Exception ex) { preview.Text = ex.Message; }
    }

    static List<FileSystemInfo> List(string folder, string q, bool showHidden)
    {
        var skip = FileAttributes.System | (showHidden ? 0 : FileAttributes.Hidden);
        if (q.Length > 0) skip |= FileAttributes.ReparsePoint;
        var opts = new EnumerationOptions { RecurseSubdirectories = q.Length > 0, IgnoreInaccessible = true, AttributesToSkip = skip };
        var sep = Path.DirectorySeparatorChar;
        return new DirectoryInfo(folder).EnumerateFileSystemInfos("*", opts)
            .Where(f => f.Name != ".git" && !f.FullName.Contains($"{sep}.git{sep}"))
            .Where(f => showHidden || !f.Name.StartsWith('.'))
            .Where(f => q.Length == 0 || f.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Take(q.Length > 0 ? 500 : 2000)
            .OrderBy(f => f is FileInfo).ThenBy(f => f.Name).ToList();
    }

    TreeViewItem Make(FileSystemInfo f, bool flat)
    {
        var folder = f is DirectoryInfo;
        var changed = status.TryGetValue(f.FullName, out var s);
        var inside = folder && status.Keys.Any(k => k.StartsWith(f.FullName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        var label = (flat ? Path.GetRelativePath(root, f.FullName) : f.Name) + (changed ? $"  {s}" : inside ? "  ●" : "");
        var icon = new System.Windows.Shapes.Path
        {
            Data = System.Windows.Media.Geometry.Parse(folder ? "M0,2 L5,2 L7,4 L14,4 L14,12 L0,12 Z" : "M2,0 L8,0 L12,4 L12,14 L2,14 Z M8,0 L8,4 L12,4"),
            Width = 15, Height = 14, Stretch = System.Windows.Media.Stretch.Uniform, StrokeThickness = 1.2, Margin = new Thickness(2, 0, 8, 0)
        };
        icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, folder ? "Accent" : "TextMuted");
        var text = new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, new TextBlock { Text = label } } };
        if (changed || inside) ((TextBlock)text.Children[1]).SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        var node = new TreeViewItem { Header = text, Tag = new Item(f.FullName, folder) };
        node.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
        try
        {
            node.ToolTip = f is FileInfo file
                ? $"{(file.Extension.Length > 0 ? file.Extension : "—")} · {(file.Length < 1024 ? $"{file.Length} B" : file.Length < 1048576 ? $"{file.Length / 1024.0:0.#} KB" : $"{file.Length / 1048576.0:0.#} MB")}"
                : Localization.T("Папка");
        }
        catch (IOException) { }
        if (!folder || flat || f.Attributes.HasFlag(FileAttributes.ReparsePoint)) return node;
        node.Items.Add(null); // placeholder, so the folder can be expanded
        node.Expanded += (_, e) =>
        {
            if (e.OriginalSource != node) return;
            expanded.Add(f.FullName);
            Safe(() =>
            {
                var children = List(f.FullName, "", hidden.IsChecked == true);
                node.Items.Clear();
                foreach (var child in children) node.Items.Add(Make(child, false));
                foreach (TreeViewItem item in node.Items) Motion.Enter(item, -10, 0);
            });
        };
        node.Collapsed += (_, e) => { if (e.OriginalSource == node) expanded.Remove(f.FullName); };
        if (expanded.Contains(f.FullName)) node.IsExpanded = true;
        return node;
    }

    void Delete()
    {
        if (Sel is not { } i || !Dialog.Confirm(Window.GetWindow(this), "Видалити в кошик?", i.Full, "Видалити")) return;
        try
        {
            if (Directory.Exists(FileOps.Guard(root, i.Full))) FileSystem.DeleteDirectory(i.Full, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            else FileSystem.DeleteFile(i.Full, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            Show(root);
        }
        catch (Exception ex) { preview.Text = ex.Message; }
    }

    string? Ask(string title, string value = "")
    {
        var box = new TextBox { Text = value, Width = 300 };
        var ok = new Button { Content = "Готово", IsDefault = true };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(box); panel.Children.Add(ok);
        var w = new Window { Title = Localization.T(title), Content = panel, Owner = Window.GetWindow(this), SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (System.Windows.Media.Brush)Application.Current.Resources["WindowBg"], Foreground = (System.Windows.Media.Brush)Application.Current.Resources["TextPrimary"] };
        ok.Click += (_, _) => w.DialogResult = true;
        box.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        Localization.Apply(w);
        var n = w.ShowDialog() == true ? box.Text.Trim() : "";
        return n.Length == 0 || n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? null : n;
    }
}
