using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
namespace Nexus;

public record TourStep(string Target, string Title, string Text, string View);
public record Lesson(string Id, string Name, TourStep[] Steps);

public static class Lessons
{
    static TourStep S(string target, string title, string text, string view = "") => new(target, title, text, view);
    public static readonly Lesson[] All =
    {
        new("start", "Повна екскурсія", new TourStep[] {
            S("", "Вітаємо в NEXUS", "Тут проєкти, файли, Git і запуск в одному вікні. Пройдемо звичайний робочий день: вибрати проєкт, змінити код, зберегти й надіслати."),
            S("AddProjectButton", "1. Додайте проєкт", "Виберіть папку з репозиторієм на комп'ютері. Ваші файли лишаються на місці."),
            S("SideActions", "Інші способи", "«Клонувати» завантажує репозиторій з GitHub. «Сканувати» знаходить кілька репозиторіїв у папці. «Акаунти» підключає GitHub."),
            S("DesktopReposList", "2. Виберіть проєкт", "Клацніть проєкт, щоб відкрити його у вкладці. Число праворуч — змінені файли. Кілька проєктів можна тримати відкритими."),
            S("ProjectSearchBlock", "Пошук і фільтри", "Шукайте за назвою, групою чи тегом. Фільтри нижче показують проєкти зі змінами, несинхронізовані чи з конфліктами."),
            S("Actions", "3. Спочатку отримайте зміни", "Перед роботою натисніть Pull. Fetch лише перевіряє, чи є нове, а Push надсилає ваші коміти.", "changes"),
            S("Tab_files", "4. Відкрийте файли", "Тут дерево файлів і вбудований редактор.", "files"),
            S("FilesPanel", "Редагуйте код", "Двічі клацніть файл. Ctrl+S зберігає, F11 розгортає редактор. Права кнопка миші в дереві відкриває дії з файлами.", "files"),
            S("ChangesPanel", "5. Перегляньте зміни", "Тут видно, що саме ви змінили. Відкинуті зміни NEXUS спершу копіює в резервну папку.", "changes"),
            S("Message", "6. Опишіть і збережіть", "Напишіть коротко, що зроблено. Коміт зберігає зміни локально. «Зберегти й надіслати» ще й надсилає їх, після вашого підтвердження.", "changes"),
            S("Tab_history", "Історія", "Останні коміти: що, коли й під яким номером.", "history"),
            S("Tab_branches", "Гілки", "Гілка дає змогу пробувати нове, не чіпаючи основний код. Тут її створюють, перемикають і зливають.", "branches"),
            S("Tab_run", "Запуск і тести", "Запускайте проєкт тут. Команди з репозиторію виконуються лише з вашої згоди.", "run"),
            S("Tab_info", "Налаштування проєкту", "Акаунт GitHub, автор комітів, група й теги, Pull Requests та Issues.", "info"),
            S("MyDayButton", "Мій день", "Що потребує вашої уваги сьогодні в усіх проєктах."),
            S("StatusRepo", "Рядок стану", "Поточний проєкт, гілка, кількість змін і акаунт. Ctrl+J відкриває вивід команд, якщо щось пішло не так."),
            S("", "Корисні клавіші", "Ctrl+K — пошук дій і проєктів. Ctrl+Tab — наступна вкладка. Ctrl+W — закрити вкладку. Уроки можна повторити в налаштуваннях."),
        }),
        new("github", "Підключення GitHub", new TourStep[] {
            S("SideActions", "Відкрийте «Акаунти»", "NEXUS входить через програму gh (GitHub CLI), тому вона має бути встановлена. Токени NEXUS не зберігає."),
            S("Tab_info", "Акаунт для проєкту", "Кожному проєкту можна призначити свій акаунт, наприклад робочий чи особистий.", "info"),
        }),
        new("git", "Операції Git", new TourStep[] {
            S("Actions", "Pull, Fetch, Push", "Pull отримує зміни, Fetch лише перевіряє, Push надсилає коміти. Без вашої дії нічого не надсилається.", "changes"),
            S("ChangesPanel", "Зміни", "Перевірте список файлів і різницю перед комітом.", "changes"),
            S("Message", "Повідомлення коміту", "Добре повідомлення пояснює, що й навіщо змінено: «Виправив пошук проєктів».", "changes"),
            S("Tab_branches", "Гілки", "Створіть гілку для нової задачі, а після перевірки злийте її в основну.", "branches"),
        }),
        new("files", "Файли та редактор", new TourStep[] {
            S("Tab_files", "Вкладка файлів", "Дерево файлів поточного проєкту. Пошук фільтрує, поки ви друкуєте.", "files"),
            S("FilesPanel", "Дії та редактор", "Права кнопка: створити, копіювати, перейменувати, видалити в кошик. У редакторі Ctrl+F шукає й замінює, Ctrl+G переходить до рядка.", "files"),
        }),
    };
}

/// <summary>Dims the window, leaves a hole over one element and explains it.</summary>
public class Tour : Grid
{
    readonly RectangleGeometry full = new(), hole = new() { RadiusX = 10, RadiusY = 10 };
    readonly TextBlock title = new() { FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock text = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 12) };
    readonly TextBlock progress = new() { Opacity = .6, FontSize = 12 };
    readonly Button back = new() { Content = "Назад" }, next = new(), skip = new() { Content = "Пропустити" };
    readonly Border card = new() { Width = 340, Padding = new Thickness(20), CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    readonly FrameworkElement owner;
    readonly Lesson lesson;
    readonly Action<string> save;
    int step;
    readonly Action<string> show;
    // The page slides in after a view switch, so the target is measured once it has stopped.
    readonly System.Windows.Threading.DispatcherTimer settle = new() { Interval = TimeSpan.FromMilliseconds(380) };

    public Tour(FrameworkElement owner, Lesson lesson, int from, Action<string> save, Action<string> show)
    {
        this.show = show;
        settle.Tick += (_, _) => { settle.Stop(); Place(); };
        this.owner = owner; this.lesson = lesson; this.save = save;
        step = Math.Clamp(from, 0, lesson.Steps.Length - 1);
        var shade = new System.Windows.Shapes.Path { Data = new CombinedGeometry(GeometryCombineMode.Exclude, full, hole), Fill = new SolidColorBrush(Color.FromArgb(185, 0, 0, 0)) };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");
        card.SetResourceReference(Border.BorderBrushProperty, "Accent");
        next.SetResourceReference(StyleProperty, "Primary");
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0), Children = { skip, back, next } };
        card.Child = new StackPanel { Children = { title, text, progress, buttons } };
        Children.Add(shade); Children.Add(card);
        SetZIndex(this, 30); SetRowSpan(this, 10); SetColumnSpan(this, 10);
        back.Click += (_, _) => Go(-1);
        next.Click += (_, _) => Go(1);
        skip.Click += (_, _) => Finish();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { Finish(); e.Handled = true; } };
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        SizeChanged += (_, _) => Place();
        Loaded += (_, _) => { Arrive(); next.Focus(); };
    }

    void Go(int by)
    {
        if (step + by >= lesson.Steps.Length) { Finish(); return; }
        step = Math.Max(0, step + by);
        save(step.ToString());
        Arrive();
    }

    void Arrive()
    {
        var view = lesson.Steps[step].View;
        if (view.Length > 0) show(view);
        Place();
        settle.Stop(); settle.Start();
    }

    void Finish() { settle.Stop(); save("done"); (Parent as Panel)?.Children.Remove(this); }

    void Place()
    {
        if (ActualWidth == 0) return;
        var s = lesson.Steps[step];
        var target = s.Target.Length == 0 ? null : owner.FindName(s.Target) as FrameworkElement;
        var visible = target is { IsVisible: true, ActualWidth: > 0 };
        title.Text = Localization.T(s.Title);
        text.Text = Localization.T(s.Text) + (!visible && s.Target.Length > 0 ? "\n\n" + Localization.T("Цього елемента зараз немає на екрані. Додайте проєкт і пройдіть урок ще раз.") : "");
        progress.Text = $"{Localization.T(lesson.Name)} · {step + 1} / {lesson.Steps.Length}";
        next.Content = Localization.T(step + 1 == lesson.Steps.Length ? "Готово" : "Далі");
        back.Content = Localization.T("Назад"); skip.Content = Localization.T("Пропустити");
        back.IsEnabled = step > 0;

        full.Rect = new Rect(0, 0, ActualWidth, ActualHeight);
        var r = new Rect(ActualWidth / 2, ActualHeight / 2, 0, 0);
        if (visible)
        {
            r = target!.TransformToVisual(this).TransformBounds(new Rect(0, 0, target.ActualWidth, target.ActualHeight));
            r.Inflate(6, 6);
            r.Intersect(full.Rect);
            // Scrolled or pushed outside the window: nothing to highlight.
            if (r.IsEmpty) { visible = false; r = new Rect(ActualWidth / 2, ActualHeight / 2, 0, 0); }
        }
        // A new geometry holds Rect.Empty, which an animation does not accept.
        var old = hole.Rect.IsEmpty ? new Rect(ActualWidth / 2, ActualHeight / 2, 0, 0) : hole.Rect;
        hole.Rect = r;
        if (Motion.Enabled) hole.BeginAnimation(RectangleGeometry.RectProperty, new RectAnimation(old, r, Motion.Ms(320)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }, FillBehavior = FillBehavior.Stop });

        card.Measure(new Size(340, double.PositiveInfinity));
        var h = card.DesiredSize.Height;
        double x = r.Left, y;
        if (!visible) { x = (ActualWidth - 340) / 2; y = (ActualHeight - h) / 2; }
        else if (r.Bottom + h + 24 < ActualHeight) y = r.Bottom + 12;
        else if (r.Top - h - 24 > 0) y = r.Top - h - 12;
        else { y = r.Top + 12; x = r.Right + 352 < ActualWidth ? r.Right + 12 : r.Left - 352 > 0 ? r.Left - 352 : r.Right - 356; }
        card.Margin = new Thickness(Math.Clamp(x, 12, Math.Max(12, ActualWidth - 352)), Math.Clamp(y, 12, Math.Max(12, ActualHeight - h - 12)), 0, 0);
        Motion.Enter(card, 0, 12);
    }
}
