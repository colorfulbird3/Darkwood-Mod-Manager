using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using ShapeEllipse = System.Windows.Shapes.Ellipse;
using ShapePath = System.Windows.Shapes.Path;
using ShapePolygon = System.Windows.Shapes.Polygon;
using ShapeRectangle = System.Windows.Shapes.Rectangle;

namespace Dmm;

public sealed partial class MainWindow : Window
{
    private readonly Manager M;

    // ---------------------------------------------------------------------
    // ---------------------------------------------------------------------
    private readonly Dictionary<string, Button> _shellNavButtons = new Dictionary<string, Button>(StringComparer.Ordinal);
    private readonly Dictionary<string, Border> _shellNavAccents = new Dictionary<string, Border>(StringComparer.Ordinal);
    private readonly Dictionary<string, ShapePath> _shellNavIcons = new Dictionary<string, ShapePath>(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _shellNavTexts = new Dictionary<string, TextBlock>(StringComparer.Ordinal);

    private Border _shellFeedback = null!;
    private TextBlock _shellFeedbackText = null!;
    private ScrollViewer _shellScroll = null!;
    private Grid _shellPageHost = null!;
    private StackPanel _shellNavPanel = null!;

    private string _shellPageKey = "home";
    private string _shellFeedbackMessage = "";
    private string _shellFeedbackKind = "info";
    private bool _shellBusy;

    private string _shellGuideGame = "";
    private string _shellGuideSaves = "";
    private bool _shellGuideCopy;

    private string _shellCrashNotice = "";
    private string _shellNoticeError = "";
    private bool _shellCrashCardDismissed;

    // ---------------------------------------------------------------------
    // 主题与静态资源
    // ---------------------------------------------------------------------
    private static readonly Dictionary<string, SolidColorBrush> ShellBrushes = new Dictionary<string, SolidColorBrush>(StringComparer.OrdinalIgnoreCase);
    private static readonly FontFamily ShellUiFont = new FontFamily("Microsoft YaHei UI, Segoe UI, Arial");
    private static readonly FontFamily ShellDisplayFont = new FontFamily("Georgia, Cambria, Times New Roman");

    private static Style? _shellButtonStyle;
    private static Style? _shellTextBoxStyle;
    private static Style? _shellCheckBoxStyle;
    private static Style? _shellListBoxStyle;
    private static Style? _shellListBoxItemStyle;
    private static Style? _shellToolTipStyle;

    private static (string Key, string Label)[] ShellNavItems => new (string Key, string Label)[]
    {
        ("home", L("首页", "Home")),
        ("mods", "MOD"),
        ("market", L("模组市场", "Market")),
        ("store", L("MOD库", "MOD Library")),
        ("profiles", L("整合包", "Playsets")),
        ("saves", L("存档", "Saves")),
        ("doctor", L("安全体检", "Health Check")),
        ("settings", L("设置", "Settings")),
        ("logs", L("日志", "Logs"))
    };

    // ---------------------------------------------------------------------
    // 程序入口
    // ---------------------------------------------------------------------
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            string home = ShellResolveHome(args);
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.DispatcherUnhandledException += (_, e) =>
            {
                e.Handled = true;
                string detail = ShellErrorText(e.Exception);
                try
                {
                    if (app.MainWindow is MainWindow win)
                    {
                        win.ShellShowFatal(detail);
                        return;
                    }
                }
                catch
                {
                    // 下方的系统错误框为兜底。
                }
                try
                {
                    MessageBox.Show(L("界面发生未处理异常：", "Unhandled UI error: ") + detail, "Darkwood Mod Manager", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                catch
                {
                    // 无法显示错误框时不再抛出，避免二次异常。
                }
            };
            var window = new MainWindow(home);
            app.Run(window);
            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                MessageBox.Show(L("启动失败：", "Startup failed: ") + ShellErrorText(ex), "Darkwood Mod Manager", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch
            {
                // 忽略错误框失败。
            }
            return 1;
        }
    }

    // 解析 --home <路径> / --home=<路径>；未提供时使用 Manager.DefaultHome()。
    // 只解析目录参数，不探测或触碰游戏与存档。
    private static string ShellResolveHome(string[] args)
    {
        string? home = null;
        if (args != null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i] ?? "";
                if (string.Equals(arg, "--home", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                        throw new InvalidOperationException(L("参数 --home 缺少管理器目录路径。用法：--home <绝对路径>", "Missing path after --home."));
                    home = args[++i];
                }
                else if (arg.StartsWith("--home=", StringComparison.OrdinalIgnoreCase))
                {
                    home = arg.Substring("--home=".Length);
                    if (string.IsNullOrWhiteSpace(home))
                        throw new InvalidOperationException(L("参数 --home= 缺少管理器目录路径。用法：--home=<绝对路径>", "Missing path after --home=."));
                }
            }
        }
        if (home == null) return Manager.DefaultHome();
        string trimmed = home.Trim().Trim('"');
        if (trimmed.Length == 0)
            throw new InvalidOperationException(L("--home 指定的管理器目录为空。", "Empty home path."));
        if (!Path.IsPathFullyQualified(trimmed))
        {
            try
            {
                trimmed = Path.GetFullPath(trimmed);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(L("--home 指定的管理器目录无效：", "Invalid home path: ") + home, ex);
            }
        }
        return trimmed;
    }

    public MainWindow(string home)
    {
        M = new Manager(home);
        languageFile = Path.Combine(home, "language.txt");
        english = ReadLanguage(languageFile);
        ShellApplyTheme(this);
        Width = 1180;
        Height = 770;
        MinWidth = 980;
        MinHeight = 650;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Title = L("Darkwood Mod Manager · 深林模组管理器", "Darkwood Mod Manager");

        _shellGuideGame = M.S.Game ?? "";
        _shellGuideSaves = M.S.Saves ?? "";
        _shellGuideCopy = M.S.ForceCopy;

        Content = ShellBuildRoot();
        Closing += ShellOnClosing;
        Closed += (_,__)=>nexus.Dispose();
        RefreshView();
    }

    private void ShellOnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (marketJob != null) { e.Cancel = true; marketJob.Cancel(); return; }
        if (_shellBusy)
        {
            e.Cancel = true;
            ShellSetFeedback(L("游戏正在运行或启动校验尚未结束：请先退出 Darkwood，等待管理器完成监测后再关闭窗口。", "Exit Darkwood and wait for monitoring to finish before closing DMM."), "warning");
        }
    }

    // ---------------------------------------------------------------------
    // 主题、画刷与控件样式
    // ---------------------------------------------------------------------
    private static SolidColorBrush ShellBrush(string hex)
    {
        string key = (hex ?? "").Trim();
        if (key.Length == 0) key = "#ECEAE3";
        if (key[0] != '#') key = "#" + key;
        lock (ShellBrushes)
        {
            if (ShellBrushes.TryGetValue(key, out SolidColorBrush? cached) && cached != null)
                return cached;
        }
        Color color;
        try
        {
            object? converted = ColorConverter.ConvertFromString(key);
            color = converted is Color c ? c : Color.FromRgb(0xEC, 0xEA, 0xE3);
        }
        catch
        {
            color = Color.FromRgb(0xEC, 0xEA, 0xE3);
        }
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        lock (ShellBrushes)
        {
            ShellBrushes[key] = brush;
        }
        return brush;
    }

    private static LinearGradientBrush ShellGradient(Point start, Point end, params (double Offset, string Hex)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = start, EndPoint = end };
        if (stops != null)
        {
            foreach ((double Offset, string Hex) stop in stops)
            {
                brush.GradientStops.Add(new GradientStop(ShellBrush(stop.Hex).Color, stop.Offset));
            }
        }
        brush.Freeze();
        return brush;
    }

    private static RadialGradientBrush ShellMoonGlow()
    {
        var brush = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.5),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x55, 0xF5, 0xE5, 0xB6), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x22, 0xF5, 0xE5, 0xB6), 0.55));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xF5, 0xE5, 0xB6), 1.0));
        brush.Freeze();
        return brush;
    }

    private static void ShellApplyTheme(Window window)
    {
        window.Background = ShellBrush("#0E1612");
        window.Foreground = ShellBrush("#ECEAE3");
        window.FontFamily = ShellUiFont;
        window.FontSize = 13.5;
        window.UseLayoutRounding = true;
        window.SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(window, TextFormattingMode.Display);

        var resources = new ResourceDictionary();
        resources[typeof(Button)] = ShellButtonStyleGet();
        resources[typeof(TextBox)] = ShellTextBoxStyleGet();
        resources[typeof(CheckBox)] = ShellCheckBoxStyleGet();
        resources[typeof(ListBox)] = ShellListBoxStyleGet();
        resources[typeof(ListBoxItem)] = ShellListBoxItemStyleGet();
        resources[typeof(ToolTip)] = ShellToolTipStyleGet();
        window.Resources = resources;
    }

    private static Style ShellButtonStyleGet()
    {
        if (_shellButtonStyle == null) _shellButtonStyle = ShellBuildButtonStyle();
        return _shellButtonStyle;
    }

    private static Style ShellTextBoxStyleGet()
    {
        if (_shellTextBoxStyle == null) _shellTextBoxStyle = ShellBuildTextBoxStyle();
        return _shellTextBoxStyle;
    }

    private static Style ShellCheckBoxStyleGet()
    {
        if (_shellCheckBoxStyle == null) _shellCheckBoxStyle = ShellBuildCheckBoxStyle();
        return _shellCheckBoxStyle;
    }

    private static Style ShellListBoxStyleGet()
    {
        if (_shellListBoxStyle == null) _shellListBoxStyle = ShellBuildListBoxStyle();
        return _shellListBoxStyle;
    }

    private static Style ShellListBoxItemStyleGet()
    {
        if (_shellListBoxItemStyle == null) _shellListBoxItemStyle = ShellBuildListBoxItemStyle();
        return _shellListBoxItemStyle;
    }

    private static Style ShellToolTipStyleGet()
    {
        if (_shellToolTipStyle == null) _shellToolTipStyle = ShellBuildToolTipStyle();
        return _shellToolTipStyle;
    }

    private static ControlTemplate ShellButtonTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var chrome = new FrameworkElementFactory(typeof(Border), "Chrome");
        chrome.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        chrome.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        chrome.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        chrome.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        chrome.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, new TemplateBindingExtension(Control.HorizontalContentAlignmentProperty));
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, new TemplateBindingExtension(Control.VerticalContentAlignmentProperty));
        presenter.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, new TemplateBindingExtension(Control.ForegroundProperty));
        chrome.AppendChild(presenter);
        template.VisualTree = chrome;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.88, "Chrome"));
        template.Triggers.Add(hover);

        var pressed = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.72, "Chrome"));
        template.Triggers.Add(pressed);

        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.42, "Chrome"));
        template.Triggers.Add(disabled);

        var focused = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        focused.Setters.Add(new Setter(Border.BorderBrushProperty, ShellBrush("#E8B45A"), "Chrome"));
        template.Triggers.Add(focused);
        return template;
    }

    private static Style ShellBuildButtonStyle()
    {
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.BackgroundProperty, ShellBrush("#1E2C24")));
        style.Setters.Add(new Setter(Control.ForegroundProperty, ShellBrush("#ECEAE3")));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, ShellBrush("#3A5143")));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(16, 9, 16, 9)));
        style.Setters.Add(new Setter(Control.FontSizeProperty, 13.5));
        style.Setters.Add(new Setter(Control.FontFamilyProperty, ShellUiFont));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Center));
        style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
        style.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));
        style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
        style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 34.0));
        style.Setters.Add(new Setter(Control.TemplateProperty, ShellButtonTemplate()));
        return style;
    }

    private static Style ShellBuildTextBoxStyle()
    {
        var style = new Style(typeof(TextBox));
        style.Setters.Add(new Setter(Control.BackgroundProperty, ShellBrush("#0E1713")));
        style.Setters.Add(new Setter(Control.ForegroundProperty, ShellBrush("#ECEAE3")));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, ShellBrush("#33483B")));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10, 7, 10, 7)));
        style.Setters.Add(new Setter(Control.FontSizeProperty, 13.5));
        style.Setters.Add(new Setter(Control.FontFamilyProperty, ShellUiFont));
        style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
        style.Setters.Add(new Setter(TextBoxBase.CaretBrushProperty, ShellBrush("#E8B45A")));
        style.Setters.Add(new Setter(TextBoxBase.SelectionBrushProperty, ShellBrush("#466450")));
        var focused = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        focused.Setters.Add(new Setter(Control.BorderBrushProperty, ShellBrush("#E8B45A")));
        style.Triggers.Add(focused);
        return style;
    }

    private static ControlTemplate ShellCheckBoxTemplate()
    {
        var template = new ControlTemplate(typeof(CheckBox));
        var root = new FrameworkElementFactory(typeof(Border), "Root");
        root.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        root.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var panel = new FrameworkElementFactory(typeof(StackPanel));
        panel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);

        var box = new FrameworkElementFactory(typeof(Border), "Box");
        box.SetValue(FrameworkElement.WidthProperty, 17.0);
        box.SetValue(FrameworkElement.HeightProperty, 17.0);
        box.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        box.SetValue(Border.BackgroundProperty, ShellBrush("#0F1814"));
        box.SetValue(Border.BorderBrushProperty, ShellBrush("#4B6455"));
        box.SetValue(Border.BorderThicknessProperty, new Thickness(1.5));
        box.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);

        var check = new FrameworkElementFactory(typeof(ShapePath), "Check");
        check.SetValue(ShapePath.DataProperty, Geometry.Parse("M 3.2,8.2 L 6.6,11.4 L 12.8,4.8"));
        check.SetValue(ShapePath.StrokeProperty, ShellBrush("#1D1608"));
        check.SetValue(ShapePath.StrokeThicknessProperty, 2.2);
        check.SetValue(ShapePath.StrokeStartLineCapProperty, PenLineCap.Round);
        check.SetValue(ShapePath.StrokeEndLineCapProperty, PenLineCap.Round);
        check.SetValue(ShapePath.StrokeLineJoinProperty, PenLineJoin.Round);
        check.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        box.AppendChild(check);
        panel.AppendChild(box);

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 0, 0, 0));
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        presenter.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, new TemplateBindingExtension(Control.ForegroundProperty));
        panel.AppendChild(presenter);
        root.AppendChild(panel);
        template.VisualTree = root;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BorderBrushProperty, ShellBrush("#E8B45A"), "Box"));
        template.Triggers.Add(hover);

        var isChecked = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        isChecked.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "Check"));
        isChecked.Setters.Add(new Setter(Border.BackgroundProperty, ShellBrush("#E8B45A"), "Box"));
        isChecked.Setters.Add(new Setter(Border.BorderBrushProperty, ShellBrush("#E8B45A"), "Box"));
        template.Triggers.Add(isChecked);

        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45, "Root"));
        template.Triggers.Add(disabled);
        return template;
    }

    private static Style ShellBuildCheckBoxStyle()
    {
        var style = new Style(typeof(CheckBox));
        style.Setters.Add(new Setter(Control.ForegroundProperty, ShellBrush("#ECEAE3")));
        style.Setters.Add(new Setter(Control.FontFamilyProperty, ShellUiFont));
        style.Setters.Add(new Setter(Control.FontSizeProperty, 13.5));
        style.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));
        style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
        style.Setters.Add(new Setter(Control.TemplateProperty, ShellCheckBoxTemplate()));
        return style;
    }

    private static Style ShellBuildListBoxStyle()
    {
        var style = new Style(typeof(ListBox));
        style.Setters.Add(new Setter(Control.BackgroundProperty, ShellBrush("#111B16")));
        style.Setters.Add(new Setter(Control.ForegroundProperty, ShellBrush("#ECEAE3")));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, ShellBrush("#2C4034")));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(4)));
        style.Setters.Add(new Setter(Control.FontFamilyProperty, ShellUiFont));
        style.Setters.Add(new Setter(Control.FontSizeProperty, 13.0));
        return style;
    }

    private static Style ShellBuildListBoxItemStyle()
    {
        var template = new ControlTemplate(typeof(ListBoxItem));
        var border = new FrameworkElementFactory(typeof(Border), "Bd");
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, new TemplateBindingExtension(Control.HorizontalContentAlignmentProperty));
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, new TemplateBindingExtension(Control.VerticalContentAlignmentProperty));
        presenter.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, new TemplateBindingExtension(Control.ForegroundProperty));
        border.AppendChild(presenter);
        template.VisualTree = border;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, ShellBrush("#1C2C24"), "Bd"));
        template.Triggers.Add(hover);

        var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Border.BackgroundProperty, ShellBrush("#294033"), "Bd"));
        selected.Setters.Add(new Setter(Control.ForegroundProperty, ShellBrush("#F5E8C8")));
        template.Triggers.Add(selected);

        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(Control.ForegroundProperty, ShellBrush("#E4EBE4")));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10, 7, 10, 7)));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
        style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
    }

    private static Style ShellBuildToolTipStyle()
    {
        var style = new Style(typeof(ToolTip));
        style.Setters.Add(new Setter(Control.BackgroundProperty, ShellBrush("#1C2A22")));
        style.Setters.Add(new Setter(Control.ForegroundProperty, ShellBrush("#ECEAE3")));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, ShellBrush("#3E5748")));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 5, 8, 5)));
        style.Setters.Add(new Setter(Control.FontSizeProperty, 12.0));
        style.Setters.Add(new Setter(Control.FontFamilyProperty, ShellUiFont));
        return style;
    }

    // ---------------------------------------------------------------------
    // 窗口骨架：左侧导航 + 右侧反馈条与独立滚动的动态内容
    // ---------------------------------------------------------------------
    private UIElement ShellBuildRoot()
    {
        var root = new Grid { Background = ShellBrush("#0E1612") };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(226) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        UIElement sidebar = ShellSidebar();
        root.Children.Add(sidebar);
        Grid.SetColumn(sidebar, 0);

        var right = new Grid
        {
            Background = ShellGradient(new Point(0.5, 0), new Point(0.5, 1), (0.0, "#111A15"), (1.0, "#0C130F"))
        };
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _shellFeedback = ShellBuildFeedbackBar();
        right.Children.Add(_shellFeedback);
        Grid.SetRow(_shellFeedback, 0);

        _shellPageHost = new Grid
        {
            Margin = new Thickness(28, 22, 28, 28),
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _shellScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false,
            Focusable = false,
            Content = _shellPageHost
        };
        right.Children.Add(_shellScroll);
        Grid.SetRow(_shellScroll, 1);

        root.Children.Add(right);
        Grid.SetColumn(right, 1);
        return root;
    }

    private UIElement ShellSidebar()
    {
        var side = new Grid
        {
            Background = ShellGradient(new Point(0.5, 0), new Point(0.5, 1), (0.0, "#0A110E"), (0.5, "#0D1612"), (1.0, "#101B16"))
        };
        side.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        side.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        side.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 品牌区：自绘松林标记 + DARKWOOD / MOD MANAGER 字标
        var brand = new StackPanel { Margin = new Thickness(18, 16, 14, 6) };
        brand.Children.Add(ShellBrandMark());
        var word = new TextBlock
        {
            Text = "DARKWOOD",
            FontFamily = ShellDisplayFont,
            FontSize = 23,
            FontWeight = FontWeights.Bold,
            Foreground = ShellBrush("#F4F0E5"),
            Margin = new Thickness(0, 4, 0, 0)
        };
        brand.Children.Add(word);
        var word2 = new TextBlock
        {
            Text = "MOD MANAGER",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = ShellBrush("#E0AE5B"),
            Margin = new Thickness(1, 3, 0, 0)
        };
        brand.Children.Add(word2);
        brand.Children.Add(new Border
        {
            Width = 36,
            Height = 2,
            CornerRadius = new CornerRadius(1),
            Background = ShellBrush("#E8B45A"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(1, 9, 0, 8)
        });
        brand.Children.Add(new TextBlock
        {
            Text = L("深林 · 本地模组管理器", "Local mod manager"),
            FontSize = 11.5,
            Foreground = ShellBrush("#93A398")
        });
        side.Children.Add(brand);
        Grid.SetRow(brand, 0);

        // 导航区
        _shellNavPanel = new StackPanel { Margin = new Thickness(12, 10, 12, 8), VerticalAlignment = VerticalAlignment.Top };
        var navTitle = new TextBlock
        {
            Text = L("导航", "Navigation"),
            FontSize = 10.5,
            Foreground = ShellBrush("#77897D"),
            Margin = new Thickness(10, 0, 0, 6)
        };
        _shellNavPanel.Children.Add(navTitle);
        foreach ((string Key, string Label) item in ShellNavItems)
        {
            _shellNavPanel.Children.Add(ShellBuildNavButton(item.Key, item.Label));
        }
        var navScroll = new ScrollViewer { Content=_shellNavPanel, VerticalScrollBarVisibility=ScrollBarVisibility.Auto, HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled }; side.Children.Add(navScroll);
        Grid.SetRow(navScroll, 1);

        // 底部版本与目录信息
        var footer = new StackPanel { Margin = new Thickness(18, 8, 16, 16) };
        footer.Children.Add(new Border
        {
            Height = 1,
            Background = ShellBrush("#1F2E26"),
            Margin = new Thickness(0, 0, 0, 10)
        });
        footer.Children.Add(new TextBlock
        {
            Text = L("版本 ", "Version ") + ShellVersion(),
            FontSize = 11.5,
            Foreground = ShellBrush("#A9B7AC")
        });
        var tagline = new TextBlock
        {
            Text = L("本地管理 · 按需联网", "Local library · Online market"),
            FontSize = 11,
            Foreground = ShellBrush("#7F9185"),
            Margin = new Thickness(0, 3, 0, 0)
        };
        footer.Children.Add(tagline);
        var rootLabel = new TextBlock
        {
            Text = L("管理器目录", "Manager folder"),
            FontSize = 10.5,
            Foreground = ShellBrush("#6F8175"),
            Margin = new Thickness(0, 10, 0, 2)
        };
        footer.Children.Add(rootLabel);
        var rootPath = new TextBlock
        {
            Text = M.L.Root,
            FontSize = 10.5,
            Foreground = ShellBrush("#8FA095"),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTipService.SetToolTip(rootPath, M.L.Root);
        footer.Children.Add(rootPath);
        side.Children.Add(footer);
        Grid.SetRow(footer, 2);
        return side;
    }

    private static Canvas ShellBrandMark()
    {
        var canvas = new Canvas { Width = 104, Height = 58, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 4) };
        var glow = new ShapeEllipse { Width = 46, Height = 46, Fill = ShellMoonGlow(), Opacity = 0.85 };
        Canvas.SetLeft(glow, 42); Canvas.SetTop(glow, 0); canvas.Children.Add(glow);
        var moon = new ShapeEllipse { Width = 24, Height = 24, Fill = ShellBrush("#F2E4BB") };
        Canvas.SetLeft(moon, 55); Canvas.SetTop(moon, 8); canvas.Children.Add(moon);
        var carve = new ShapeEllipse { Width = 21, Height = 21, Fill = ShellBrush("#0B1310") };
        Canvas.SetLeft(carve, 63); Canvas.SetTop(carve, 3); canvas.Children.Add(carve);
        var star1 = new ShapeEllipse { Width = 3, Height = 3, Fill = ShellBrush("#F1D79A") };
        Canvas.SetLeft(star1, 94); Canvas.SetTop(star1, 18); canvas.Children.Add(star1);
        var star2 = new ShapeEllipse { Width = 2, Height = 2, Fill = ShellBrush("#D7E6DA"), Opacity = 0.7 };
        Canvas.SetLeft(star2, 37); Canvas.SetTop(star2, 7); canvas.Children.Add(star2);
        var star3 = new ShapeEllipse { Width = 2, Height = 2, Fill = ShellBrush("#D7E6DA"), Opacity = 0.55 };
        Canvas.SetLeft(star3, 86); Canvas.SetTop(star3, 34); canvas.Children.Add(star3);

        ShellAddPine(canvas, 16, 55, 26, "#2B5745");
        ShellAddPine(canvas, 30, 55, 40, "#38705A");
        ShellAddPine(canvas, 44, 55, 32, "#2F604D");
        ShellAddPine(canvas, 61, 55, 22, "#28503F");
        ShellAddPine(canvas, 74, 55, 38, "#3A745D");
        ShellAddPine(canvas, 91, 55, 24, "#2B5745");
        var mist = new ShapeEllipse { Width = 94, Height = 11, Fill = ShellBrush("#BBD6C6"), Opacity = 0.13 };
        Canvas.SetLeft(mist, 4); Canvas.SetTop(mist, 46); canvas.Children.Add(mist);
        var ground = new ShapeRectangle { Width = 98, Height = 2, RadiusX = 1, RadiusY = 1, Fill = ShellBrush("#1D3A2E") };
        Canvas.SetLeft(ground, 2); Canvas.SetTop(ground, 55); canvas.Children.Add(ground);
        return canvas;
    }

    private Button ShellBuildNavButton(string key, string label)
    {
        var accent = new Border
        {
            Width = 3,
            Height = 18,
            CornerRadius = new CornerRadius(2),
            Background = ShellBrush("#E8B45A"),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var icon = new ShapePath
        {
            Data = Geometry.Parse(ShellNavIconData(key)),
            Stroke = ShellBrush("#7F9285"),
            StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent,
            Width = 18,
            Height = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var text = new TextBlock
        {
            Text = label,
            FontSize = 13.5,
            Foreground = ShellBrush("#C3CEC5"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(accent); Grid.SetColumn(accent, 0);
        content.Children.Add(icon); Grid.SetColumn(icon, 1);
        content.Children.Add(text); Grid.SetColumn(text, 2);

        var button = new Button
        {
            Content = content,
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7, 0, 8, 0),
            Height = 38,
            MinHeight = 38,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 3),
            Focusable = true,
            Cursor = Cursors.Hand
        };
        button.Click += (_, __) => ShowPage(key);

        _shellNavButtons[key] = button;
        _shellNavAccents[key] = accent;
        _shellNavIcons[key] = icon;
        _shellNavTexts[key] = text;
        return button;
    }

    private static string ShellNavIconData(string key)
    {
        switch (key)
        {
            case "home":
                return "M 2,9 L 9,2.5 L 16,9 M 4.2,8.2 L 4.2,15.5 L 13.8,15.5 L 13.8,8.2";
            case "mods":
                return "M 9,2 L 15.5,5.5 L 15.5,12.5 L 9,16 L 2.5,12.5 L 2.5,5.5 Z M 2.5,5.5 L 9,9 L 15.5,5.5 M 9,9 L 9,16";
            case "market": return "M 2,7 L 4,3 L 14,3 L 16,7 L 2,7 M 4,7 L 4,15 L 14,15 L 14,7 M 8,15 L 8,10 L 11,10 L 11,15";
            case "profiles":
                return "M 9,2.5 L 16,6.5 L 9,10.5 L 2,6.5 Z M 3.5,10.2 L 9,13.2 L 14.5,10.2 M 3.5,13 L 9,16 L 14.5,13";
            case "saves":
                return "M 3,5.5 L 15,5.5 L 15,15.5 L 3,15.5 Z M 2,2.5 L 16,2.5 L 16,5.5 L 2,5.5 Z M 7,9.5 L 11,9.5";
            case "doctor":
                return "M 9,2 L 15,4.5 L 15,9.5 C 15,12.8 12.4,14.8 9,16 C 5.6,14.8 3,12.8 3,9.5 L 3,4.5 Z M 9,6.2 L 9,12 M 6.2,9 L 11.8,9";
            case "settings":
                return "M 3,5 L 15,5 M 3,9 L 15,9 M 3,13 L 15,13 M 4.5,5 A 1.5,1.5 0 1 1 7.5,5 A 1.5,1.5 0 1 1 4.5,5 M 10.5,9 A 1.5,1.5 0 1 1 13.5,9 A 1.5,1.5 0 1 1 10.5,9 M 5.5,13 A 1.5,1.5 0 1 1 8.5,13 A 1.5,1.5 0 1 1 5.5,13";
            case "logs":
                return "M 4,2.5 L 11,2.5 L 14.5,6 L 14.5,15.5 L 4,15.5 Z M 11,2.5 L 11,6 L 14.5,6 M 6.5,9 L 12,9 M 6.5,11.5 L 12,11.5 M 6.5,13.8 L 10,13.8";
            default:
                return "M 3,3 L 15,3 L 15,15 L 3,15 Z";
        }
    }

    private static string ShellVersion()
    {
        try
        {
            Version? version = typeof(MainWindow).Assembly.GetName().Version;
            if (version != null)
                return version.Major + "." + version.Minor + "." + Math.Max(0, version.Build);
        }
        catch
        {
            // 使用回退版本号。
        }
        return "0.2.0";
    }

    private Border ShellBuildFeedbackBar()
    {
        _shellFeedbackText = new TextBlock
        {
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            FontFamily = ShellUiFont
        };
        var dismiss = new Button
        {
            Content = "×",
            Width = 28,
            Height = 26,
            MinHeight = 0,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = ShellBrush("#B9C7BC"),
            FontSize = 14,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(dismiss, L("关闭提示", "Dismiss"));
        dismiss.Click += (_, __) => ShellClearFeedback();

        var inner = new Grid();
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inner.Children.Add(_shellFeedbackText);
        Grid.SetColumn(_shellFeedbackText, 0);
        inner.Children.Add(dismiss);
        Grid.SetColumn(dismiss, 1);

        return new Border
        {
            Margin = new Thickness(28, 16, 28, 0),
            Padding = new Thickness(14, 9, 10, 9),
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Child = inner,
            Visibility = Visibility.Collapsed
        };
    }

    private static void ShellFeedbackColors(string kind, out string fg, out string bg, out string border)
    {
        switch ((kind ?? "").Trim().ToLowerInvariant())
        {
            case "success":
                fg = "#8FD3A9"; bg = "#14261D"; border = "#2F5A44"; break;
            case "error":
                fg = "#F29A8F"; bg = "#2B1916"; border = "#5E322C"; break;
            case "warning":
                fg = "#F0C575"; bg = "#2A2317"; border = "#5C4A27"; break;
            default:
                fg = "#C9D9CD"; bg = "#16231D"; border = "#30483B"; break;
        }
    }

    private void ShellSetFeedback(string message, string kind = "info")
    {
        _shellFeedbackMessage = message ?? "";
        _shellFeedbackKind = string.IsNullOrWhiteSpace(kind) ? "info" : kind;
        ShellUpdateFeedbackBar();
    }

    private void ShellClearFeedback()
    {
        _shellFeedbackMessage = "";
        ShellUpdateFeedbackBar();
    }

    private void ShellUpdateFeedbackBar()
    {
        if (_shellFeedback == null) return;
        if (string.IsNullOrWhiteSpace(_shellFeedbackMessage))
        {
            _shellFeedback.Visibility = Visibility.Collapsed;
            return;
        }
        ShellFeedbackColors(_shellFeedbackKind, out string fg, out string bg, out string border);
        _shellFeedback.Background = ShellBrush(bg);
        _shellFeedback.BorderBrush = ShellBrush(border);
        _shellFeedbackText.Foreground = ShellBrush(fg);
        _shellFeedbackText.Text = _shellFeedbackMessage;
        _shellFeedback.Visibility = Visibility.Visible;
    }

    private static string ShellErrorText(Exception? ex)
    {
        if (ex == null) return L("未知错误", "Unknown error");
        var sb = new StringBuilder();
        int depth = 0;
        Exception? current = ex;
        while (current != null && depth < 5)
        {
            if (depth > 0) sb.Append(" ← ");
            sb.Append(current.GetType().Name);
            if (!string.IsNullOrWhiteSpace(current.Message))
                sb.Append("：").Append(current.Message.Trim());
            if (depth == 0 && current is AggregateException aggregate && aggregate.InnerExceptions.Count > 0)
                current = aggregate.InnerExceptions[0];
            else
                current = current.InnerException;
            depth++;
        }
        return sb.ToString();
    }

    // ---------------------------------------------------------------------
    // 共享界面组件
    // ---------------------------------------------------------------------
    private Button Btn(string text, Action click, bool primary = false)
    {
        var button = new Button
        {
            Content = text ?? "",
            Background = ShellBrush(primary ? "#E8B45A" : "#1E2C24"),
            Foreground = ShellBrush(primary ? "#241808" : "#ECEAE3"),
            BorderBrush = ShellBrush(primary ? "#F5D28F" : "#3A5143"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 9, 16, 9),
            FontSize = 13.5,
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            MinHeight = 36,
            Cursor = Cursors.Hand,
            Focusable = true,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        if (click != null)
        {
            button.Click += (_, __) =>
            {
                try
                {
                    click();
                }
                catch (Exception ex)
                {
                    ShellSetFeedback(L("操作失败：", "Operation failed: ") + ShellErrorText(ex), "error");
                }
            };
        }
        return button;
    }

    private TextBlock Txt(string text, double size = 14, string color = "#ECEAE3")
    {
        return new TextBlock
        {
            Text = text ?? "",
            FontSize = size,
            Foreground = ShellBrush(string.IsNullOrWhiteSpace(color) ? "#ECEAE3" : color),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = Math.Round(size * 1.55, 1),
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontFamily = ShellUiFont
        };
    }

    private Border Card(UIElement body)
    {
        return new Border
        {
            Background = ShellBrush("#18231D"),
            BorderBrush = ShellBrush("#2C4034"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18),
            Child = body
        };
    }

    private StackPanel Stack(params UIElement[] nodes)
    {
        var panel = new StackPanel { Orientation = Orientation.Vertical };
        if (nodes != null)
        {
            foreach (UIElement node in nodes)
            {
                if (node == null) continue;
                if (node is FrameworkElement fe && fe.Margin.Equals(default(Thickness)))
                    fe.Margin = new Thickness(0, 0, 0, 10);
                panel.Children.Add(node);
            }
        }
        return panel;
    }

    private WrapPanel Row(params UIElement[] nodes)
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal };
        if (nodes != null)
        {
            foreach (UIElement node in nodes)
            {
                if (node == null) continue;
                if (node is FrameworkElement fe && fe.Margin.Equals(default(Thickness)))
                    fe.Margin = new Thickness(0, 0, 10, 10);
                panel.Children.Add(node);
            }
        }
        return panel;
    }

    private void Run(Action action, string success)
    {
        if (action == null) throw new ArgumentNullException(nameof(action));
        try
        {
            action();
            ShellSetFeedback(string.IsNullOrWhiteSpace(success) ? L("操作完成。", "Done.") : success, "success");
        }
        catch (Exception ex)
        {
            ShellSetFeedback(L("操作失败：", "Operation failed: ") + ShellErrorText(ex), "error");
        }
        finally
        {
            try
            {
                RefreshView();
            }
            catch (Exception ex)
            {
                ShellSetFeedback(L("刷新界面失败：", "Refresh failed: ") + ShellErrorText(ex), "error");
            }
        }
    }

    private bool Confirm(string text)
    {
        if (!Dispatcher.CheckAccess())
            return (bool)Dispatcher.Invoke(new Func<bool>(() => Confirm(text)));
        Window dialog = ShellDialog(L("请确认", "Please confirm"), 540, out StackPanel body);
        var message = Txt(text ?? "", 13.5, "#D8DFD6");
        message.LineHeight = 22;
        message.Margin = new Thickness(0, 0, 0, 16);
        body.Children.Add(message);

        bool result = false;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = Btn(L("取消", "Cancel"), () => { result = false; dialog.Close(); }, false);
        cancel.IsCancel = true;
        cancel.Margin = new Thickness(0, 0, 10, 0);
        var ok = Btn(L("确认", "Confirm"), () => { result = true; dialog.Close(); }, true);
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        body.Children.Add(buttons);

        dialog.Loaded += (_, __) =>
        {
            try { cancel.Focus(); } catch { }
        };
        ShellOwnDialog(dialog);
        dialog.ShowDialog();
        return result;
    }

    private string? Ask(string title, string initial = "")
    {
        if (!Dispatcher.CheckAccess())
            return (string?)Dispatcher.Invoke(new Func<string?>(() => Ask(title, initial)));
        Window dialog = ShellDialog(string.IsNullOrWhiteSpace(title) ? L("输入", "Input") : title, 520, out StackPanel body);
        var input = new TextBox
        {
            Text = initial ?? "",
            MinHeight = 38,
            Margin = new Thickness(0, 0, 0, 16),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        input.AcceptsReturn = false;
        input.AcceptsTab = false;
        body.Children.Add(input);

        string? result = null;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = Btn(L("取消", "Cancel"), () => { result = null; dialog.Close(); }, false);
        cancel.IsCancel = true;
        cancel.Margin = new Thickness(0, 0, 10, 0);
        var ok = Btn(L("确定", "OK"), () => { result = input.Text ?? ""; dialog.Close(); }, true);
        ok.IsDefault = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        body.Children.Add(buttons);

        dialog.Loaded += (_, __) =>
        {
            try
            {
                input.Focus();
                input.SelectAll();
            }
            catch { }
        };
        ShellOwnDialog(dialog);
        dialog.ShowDialog();
        return result;
    }

    private string? Folder()
    {
        try
        {
            using var dialog = new System.Windows.Forms.FolderBrowserDialog();
            dialog.Description = L("选择文件夹", "Select folder");
            dialog.ShowNewFolderButton = false;
            System.Windows.Forms.DialogResult result = dialog.ShowDialog();
            if (result == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
                return dialog.SelectedPath;
            return null;
        }
        catch (Exception ex)
        {
            ShellSetFeedback(L("无法打开文件夹选择器：", "Cannot open folder picker: ") + ShellErrorText(ex), "error");
            return null;
        }
    }

    private string? Pick(string filter)
    {
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = L("选择文件", "Select file"),
                Filter = string.IsNullOrWhiteSpace(filter) ? L("所有文件 (*.*)|*.*", "All files (*.*)|*.*") : filter,
                CheckFileExists = true,
                CheckPathExists = true,
                Multiselect = false
            };
            bool? ok = IsLoaded && IsVisible ? dialog.ShowDialog(this) : dialog.ShowDialog();
            return ok == true && !string.IsNullOrWhiteSpace(dialog.FileName) ? dialog.FileName : null;
        }
        catch (Exception ex)
        {
            ShellSetFeedback(L("无法打开文件选择器：", "Cannot open file picker: ") + ShellErrorText(ex), "error");
            return null;
        }
    }

    private void ShowPage(string key)
    {
        string normalized = (key ?? "").Trim().ToLowerInvariant();
        if (normalized != "home" && normalized != "mods" && normalized != "market" && normalized != "store" && normalized != "profiles" && normalized != "saves" &&
            normalized != "doctor" && normalized != "settings" && normalized != "logs")
            normalized = "home";
        _shellPageKey = normalized;
        ShellRenderPage();
        ShellUpdateNav();
        try { _shellScroll.ScrollToTop(); } catch { }
    }

    private void RefreshView()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(new Action(RefreshView));
            return;
        }
        ShellRefreshNotice();
        ShellRenderPage();
        ShellUpdateNav();
        ShellUpdateBusyUi();
    }

    private void ShellRenderPage()
    {
        UIElement view;
        try
        {
            switch (_shellPageKey)
            {
                case "mods":
                    view = ModsPage();
                    break;
                case "market": view = MarketPage(); break;
                case "store":
                    view = StorePage();
                    break;
                case "profiles":
                    view = ProfilesPage();
                    break;
                case "saves":
                    view = SavesPage();
                    break;
                case "doctor":
                    view = DoctorPage();
                    break;
                case "settings":
                    view = SettingsPage();
                    break;
                case "logs":
                    view = LogsPage();
                    break;
                case "home":
                default:
                    view = Home();
                    break;
            }
            if (view == null)
                view = Stack(Txt(L("此页面暂不可用。", "Page unavailable."), 14, "#E5B45C"));
        }
        catch (Exception ex)
        {
            view = Stack(
                Txt(L("页面加载失败", "Page load failed"), 20, "#F29A8F"),
                Txt(L("加载“", "Error loading “") + _shellPageKey + L("”页面时发生异常：", "”: ") + ShellErrorText(ex), 13, "#D8DFD6"),
                Row(
                    Btn(L("返回首页", "Home"), () => ShowPage("home"), true),
                    Btn(L("重试刷新", "Retry"), () => RefreshView(), false)
                )
            );
        }
        _shellPageHost.Children.Clear();
        _shellPageHost.Children.Add(view);
        _shellPageHost.IsEnabled = !_shellBusy;
    }

    private void ShellUpdateNav()
    {
        foreach (KeyValuePair<string, Button> pair in _shellNavButtons)
        {
            bool selected = string.Equals(pair.Key, _shellPageKey, StringComparison.Ordinal);
            Button button = pair.Value;
            button.Background = selected ? ShellBrush("#1C2D24") : Brushes.Transparent;
            button.BorderBrush = selected ? ShellBrush("#36513F") : Brushes.Transparent;
            if (_shellNavTexts.TryGetValue(pair.Key, out TextBlock? text) && text != null)
            {
                text.Foreground = ShellBrush(selected ? "#F5E8C8" : "#C3CEC5");
                text.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            }
            if (_shellNavIcons.TryGetValue(pair.Key, out ShapePath? icon) && icon != null)
                icon.Stroke = ShellBrush(selected ? "#E8B45A" : "#7F9285");
            if (_shellNavAccents.TryGetValue(pair.Key, out Border? accent) && accent != null)
                accent.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ShellUpdateBusyUi()
    {
        if (_shellPageHost != null) _shellPageHost.IsEnabled = !_shellBusy;
        if (_shellNavPanel != null) _shellNavPanel.IsEnabled = !_shellBusy;
        Mouse.OverrideCursor = _shellBusy ? Cursors.Wait : null;
    }

    private void ShellSetBusy(bool busy, string? message = null)
    {
        _shellBusy = busy;
        if (!string.IsNullOrWhiteSpace(message))
            ShellSetFeedback(message!, "info");
        ShellUpdateBusyUi();
    }

    // ---------------------------------------------------------------------
    // 启动游戏（异步禁用 UI、等待退出、崩溃提示与恢复选项）
    // ---------------------------------------------------------------------
    private void StartGame()
    {
        _ = ShellStartGameAsync();
    }

    private async Task ShellStartGameAsync()
    {
        try
        {
            if (_shellBusy) return;
            if (!M.S.Managed)
            {
                ShellSetFeedback(L("还没有开始管理游戏：请先到“设置”确认并开始管理，然后再启动。", "Start managing Darkwood in Settings first."), "warning");
                ShowPage("settings");
                return;
            }
            bool running = false;
            try { running = M.IsRunning(); } catch { running = false; }
            if (running)
            {
                ShellSetFeedback(L("Darkwood 正在运行或存在运行会话，请先退出游戏并等待监测结束。", "Darkwood is running or a session is active."), "warning");
                RefreshView();
                return;
            }
            if (File.Exists(Path.Combine(M.S.Game, "steam_appid.txt")))
            {
                var steam = System.Diagnostics.Process.GetProcessesByName("steam");
                foreach (var process in steam) process.Dispose();
                if (steam.Length == 0 && !Confirm(L("Steam 还没打开。建议先打开 Steam，再回来启动游戏，否则可能加载不到模组。\n仍要直接启动吗？", "Start Steam first. Continue anyway?"))) return;
            }
            ShellSetBusy(true, L("正在检查模组并备份存档…", "Checking mods and backing up saves…"));
            await Task.Yield();
            int code = await Task.Run<int>(async () => await M.LaunchAsync());

            string crash = ShellReadCrashNoticeSafe();
            _shellCrashCardDismissed = false;
            ShellSetBusy(false);
            if (!string.IsNullOrWhiteSpace(crash))
            {
                _shellCrashNotice = crash;
                RefreshView();
                ShellSetFeedback(L("游戏没有正常退出：详情已保留，可以在首页用空整合包启动，或恢复上一整合包。", "Game exited unexpectedly. See Home for details."), "error");
                string choice = ShellCrashDialog(crash);
                if (choice == "empty") ShellUseEmptyProfile();
                else if (choice == "previous") ShellUsePreviousProfile();
                else RefreshView();
            }
            else if (code == 0)
            {
                RefreshView();
                ShellSetFeedback(L("Darkwood 已正常退出。", "Darkwood closed normally."), "success");
            }
            else
            {
                RefreshView();
                ShellSetFeedback(L("Darkwood 已退出，但没有正常结束（退出码 ", "Darkwood exited unexpectedly (code ") + code + L("）；详情已记到日志和最近错误。", "). See logs for details."), "warning");
            }
        }
        catch (Exception ex)
        {
            string crash = ShellReadCrashNoticeSafe();
            _shellCrashCardDismissed = false;
            if (!string.IsNullOrWhiteSpace(crash)) _shellCrashNotice = crash;
            ShellSetBusy(false);
            try { RefreshView(); } catch { }
            ShellSetFeedback(L("启动失败：", "Startup failed: ") + ShellErrorText(ex), "error");
        }
        finally
        {
            if (_shellBusy) ShellSetBusy(false);
        }
    }

    private string ShellReadCrashNoticeSafe()
    {
        try
        {
            return M.CrashNotice() ?? "";
        }
        catch
        {
            return "";
        }
    }

    private void ShellRefreshNotice()
    {
        _shellNoticeError = "";
        string notice = "";
        try
        {
            notice = M.CrashNotice() ?? "";
        }
        catch (Exception ex)
        {
            _shellNoticeError = ShellErrorText(ex);
            notice = "";
        }
        if (notice.Length == 0) _shellCrashCardDismissed = false;
        _shellCrashNotice = _shellCrashCardDismissed ? "" : notice;
    }

    private bool ShellHasPrevious()
    {
        string previous = M.S.Previous ?? "";
        string active = M.S.Active ?? "";
        return !string.IsNullOrWhiteSpace(previous) && !string.Equals(previous, active, StringComparison.OrdinalIgnoreCase);
    }

    private string ShellNextEmptyProfileName()
    {
        const string baseName = "空整合包-安全模式";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            List<Profile> profiles = Profiles.List(M.L);
            if (profiles != null)
            {
                foreach (Profile profile in profiles)
                {
                    if (profile != null && !string.IsNullOrWhiteSpace(profile.Name)) names.Add(profile.Name);
                }
            }
        }
        catch
        {
            // 读取失败时仍用基础名让 Manager 做最终校验。
        }
        if (!names.Contains(baseName)) return baseName;
        for (int i = 2; i < 1000; i++)
        {
            string candidate = baseName + "-" + i;
            if (!names.Contains(candidate)) return candidate;
        }
        return baseName + "-" + DateTime.Now.ToString("HHmmss");
    }

    private void ShellUseEmptyProfile()
    {
        if (!Confirm(L("将新建一个不含模组的空整合包并设为当前整合包。\n\n当前整合包会保留，不会删除文件；切换前会检查配置并备份存档。继续吗？", "Create and activate an empty playset? Your current playset will be kept.")))
            return;
        Run(() =>
        {
            string name = ShellNextEmptyProfileName();
            M.Create(name, null);
            M.Switch(name);
            _shellCrashCardDismissed = true;
        }, L("已切换到空整合包，现在可以尝试启动游戏。", "Empty playset active. Try launching again."));
    }

    private void ShellUsePreviousProfile()
    {
        string previous = M.S.Previous ?? "";
        if (string.IsNullOrWhiteSpace(previous) || string.Equals(previous, M.S.Active ?? "", StringComparison.OrdinalIgnoreCase))
        {
            ShellSetFeedback(L("没有可恢复的上一整合包。", "No previous playset available."), "warning");
            return;
        }
        if (!Confirm(L("将把上一整合包“", "Restore “") + previous + L("”切回当前整合包。\n\n当前整合包会保留；切换前会检查配置并备份存档。继续吗？", "” as the active playset? Your current playset will be kept.")))
            return;
        Run(() =>
        {
            M.RestorePrevious();
            _shellCrashCardDismissed = true;
        }, L("已恢复上一整合包“", "Restored “") + previous + "”。");
    }

    private string ShellCrashDialog(string notice)
    {
        Window dialog = ShellDialog(L("游戏异常退出", "Unexpected exit"), 600, out StackPanel body);
        var text = Txt(notice ?? "", 13, "#F0D5CE");
        text.LineHeight = 21;
        var scroll = new ScrollViewer
        {
            MaxHeight = 190,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = text,
            Margin = new Thickness(0, 0, 0, 12),
            Focusable = false
        };
        body.Children.Add(scroll);
        var desc = Txt(L("Darkwood 上次没有正常退出。可以改用不含模组的空整合包启动，或恢复上一整合包；切换时会检查配置并备份存档。", "Darkwood closed unexpectedly. Try an empty playset or restore your previous one."), 12.5, "#D6E0D7");
        desc.Margin = new Thickness(0, 0, 0, 14);
        body.Children.Add(desc);

        string result = "later";
        bool hasPrevious = ShellHasPrevious();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var later = Btn(L("稍后决定", "Later"), () => { result = "later"; dialog.Close(); }, false);
        later.Margin = new Thickness(0, 0, 10, 0);
        var empty = Btn(L("使用空整合包", "Use empty playset"), () => { result = "empty"; dialog.Close(); }, !hasPrevious);
        empty.Margin = new Thickness(0, 0, 10, 0);
        var previous = Btn(L("恢复上一整合包", "Restore previous"), () => { result = "previous"; dialog.Close(); }, hasPrevious);
        previous.IsEnabled = hasPrevious;
        if (!hasPrevious) ToolTipService.SetToolTip(previous, L("没有可恢复的上一整合包。", "No previous playset available."));
        buttons.Children.Add(later);
        buttons.Children.Add(empty);
        buttons.Children.Add(previous);
        body.Children.Add(buttons);

        dialog.Loaded += (_, __) =>
        {
            try { later.Focus(); } catch { }
        };
        ShellOwnDialog(dialog);
        dialog.ShowDialog();
        return result;
    }

    private void ShellShowFatal(string detail)
    {
        ShellSetFeedback(L("界面发生未处理异常：", "Unhandled UI error: ") + detail, "error");
        try
        {
            Window dialog = ShellDialog(L("界面异常", "UI error"), 580, out StackPanel body);
            var text = Txt(L("界面出了点问题，已经拦住，程序不会直接退出。请把下面的信息留给帮忙排查的人：\n\n", "DMM caught an error. Check the logs for details.") + detail, 13, "#F0D5CE");
            text.LineHeight = 21;
            text.Margin = new Thickness(0, 0, 0, 16);
            body.Children.Add(text);
            var ok = Btn(L("知道了", "OK"), () => dialog.Close(), true);
            ok.HorizontalAlignment = HorizontalAlignment.Right;
            body.Children.Add(ok);
            ShellOwnDialog(dialog);
            dialog.ShowDialog();
        }
        catch
        {
            // 忽略错误弹窗本身的异常。
        }
    }

    // ---------------------------------------------------------------------
    // 自定义深色模态对话框（统一按钮与确认体验）
    // ---------------------------------------------------------------------
    private Window ShellDialog(string title, double width, out StackPanel body)
    {
        var dialog = new Window
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Darkwood Mod Manager" : title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ShellBrush("#121C17"),
            FontFamily = ShellUiFont,
            FontSize = 13.5,
            Foreground = ShellBrush("#ECEAE3"),
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
            ShowActivated = true
        };
        ShellApplyTheme(dialog);
        dialog.Background = ShellBrush("#121C17");

        var root = new Border
        {
            Background = ShellBrush("#121C17"),
            BorderBrush = ShellBrush("#3A5546"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(20, 14, 20, 18)
        };
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new Grid { Margin = new Thickness(0, 0, 0, 12), Background = Brushes.Transparent, Cursor = Cursors.SizeAll };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleText = Txt(title ?? "", 16, "#F5F1E5");
        titleText.FontWeight = FontWeights.SemiBold;
        titleText.VerticalAlignment = VerticalAlignment.Center;
        titleText.Margin = new Thickness(0, 0, 8, 0);
        var close = new Button
        {
            Content = "×",
            Width = 28,
            Height = 26,
            MinHeight = 0,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = ShellBrush("#A9B7AC"),
            FontSize = 15,
            Cursor = Cursors.Hand,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(close, L("关闭", "Close"));
        close.Click += (_, __) => { try { dialog.Close(); } catch { } };
        header.Children.Add(titleText);
        Grid.SetColumn(titleText, 0);
        header.Children.Add(close);
        Grid.SetColumn(close, 1);
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try { dialog.DragMove(); } catch { }
            }
        };
        grid.Children.Add(header);
        Grid.SetRow(header, 0);

        body = new StackPanel { Orientation = Orientation.Vertical };
        grid.Children.Add(body);
        Grid.SetRow(body, 1);

        root.Child = grid;
        dialog.Content = root;
        return dialog;
    }

    private void ShellOwnDialog(Window dialog)
    {
        try
        {
            if (IsLoaded && IsVisible)
                dialog.Owner = this;
            else
                dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        catch
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    // ---------------------------------------------------------------------
    // 主屏（Home）
    // ---------------------------------------------------------------------
    private UIElement Home()
    {
        bool configured = !string.IsNullOrWhiteSpace(M.S.Game) || !string.IsNullOrWhiteSpace(M.S.Saves) || M.S.Managed;
        if (!configured) return ShellGuide();

        Profile? current = null;
        string currentError = "";
        if (M.S.Managed && !string.IsNullOrWhiteSpace(M.S.Active))
        {
            try
            {
                current = M.Current();
            }
            catch (Exception ex)
            {
                currentError = ShellErrorText(ex);
            }
        }
        List<Finding> findings = ShellInspectFindings();
        int errors = 0;
        int warnings = 0;
        int oks = 0;
        int total = 0;
        int enabled = 0;
        foreach (Finding finding in findings)
        {
            string level = (finding.Level ?? "").Trim().ToLowerInvariant();
            if (level == "error") errors++;
            else if (level == "warning") warnings++;
            else if (level == "ok") oks++;
        }
        if (current != null && current.Mods != null)
        {
            foreach (Mod mod in current.Mods)
            {
                if (mod == null) continue;
                total++;
                if (mod.Enabled) enabled++;
            }
        }

        var page = new StackPanel { Orientation = Orientation.Vertical };
        if (!string.IsNullOrWhiteSpace(_shellCrashNotice))
        {
            page.Children.Add(ShellCrashCard());
        }
        page.Children.Add(ShellHero(M.S.Managed, current, enabled, total, errors, warnings, oks, currentError));
        if (!M.S.Managed)
        {
            // The hero already links directly to first-time setup.
            return page;
        }
        page.Children.Add(ShellQuickActionsCard());
        if (errors > 0 || warnings > 0 || !string.IsNullOrWhiteSpace(M.S.LastError) || !string.IsNullOrWhiteSpace(_shellNoticeError))
        {
            Border safetyCard = Card(ShellSafetySummary(M.S.Managed, errors, warnings, oks, findings));
            safetyCard.Margin = new Thickness(0, 0, 0, 16);
            page.Children.Add(safetyCard);
        }
        page.Children.Add(ShellModsPreviewCard(M.S.Managed, current, currentError));
        return page;
    }

    private Border ShellUnmanagedNextCard()
    {
        var panel = new StackPanel();
        panel.Children.Add(ShellCardHeader(L("下一步：开始管理游戏", "Next: start managing"), L("只需再到设置里确认一次", "Confirm in Settings")));
        TextBlock text = Txt(L("第一次开始管理时，会先备份你现有的模组和设置，并把原模组保留为一个整合包，不会删除原模组。开始前请先完全退出 Darkwood。", "DMM backs up existing mods and settings before managing the game."), 13, "#C9D5CB");
        text.Margin = new Thickness(0, 0, 0, 12);
        panel.Children.Add(text);
        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(ShellActionBtn(L("前往设置并开始管理", "Open Settings"), () => ShowPage("settings"), true));
        row.Children.Add(ShellActionBtn(L("查看体检结果", "Health Check"), () => ShowPage("doctor"), false));
        panel.Children.Add(row);
        return Card(panel);
    }

    private List<Finding> ShellInspectFindings()
    {
        try
        {
            List<Finding> list = M.Inspect();
            var result = new List<Finding>();
            if (list != null)
            {
                foreach (Finding finding in list)
                {
                    if (finding != null) result.Add(finding);
                }
            }
            return result;
        }
        catch (Exception ex)
        {
            return new List<Finding> { new Finding("error", "inspect.ui", L("检查游戏环境失败：", "Environment check failed: ") + ShellErrorText(ex)) };
        }
    }

    private Border ShellHero(bool managed, Profile? current, int enabled, int total, int errors, int warnings, int oks, string currentError)
    {
        string activeTitle;
        if (!managed) activeTitle = L("还没开始管理游戏", "Not managed yet");
        else if (current != null && !string.IsNullOrWhiteSpace(current.Name)) activeTitle = current.Name;
        else if (!string.IsNullOrWhiteSpace(M.S.Active)) activeTitle = M.S.Active;
        else activeTitle = L("还没有当前整合包", "No active playset");

        string subtitle;
        if (!managed)
            subtitle = L("先退出游戏，再去设置里点“开始管理”。已有模组会先备份，再放进第一个整合包。", "Exit the game and start managing it in Settings. Existing mods will be backed up.");
        else if (!string.IsNullOrEmpty(currentError))
            subtitle = L("读取当前整合包失败，请到“安全体检”或日志里查看原因，再决定是否继续。", "Cannot read playset. Check Health Check or Logs.");
        else
            subtitle = L("先打开 Steam，再启动游戏。每次启动前都会检查模组并备份存档。", "Start Steam first. DMM backs up saves before launch.");

        string safetyFg;
        string safetyBg;
        string safetyBorder;
        string safetyShort;
        if (errors > 0)
        {
            safetyFg = "#F29A8F"; safetyBg = "#2B1916"; safetyBorder = "#5E322C"; safetyShort = L("需处理（", "Errors (") + errors + L(" 项）", ")");
        }
        else if (warnings > 0)
        {
            safetyFg = "#F0C575"; safetyBg = "#2A2317"; safetyBorder = "#5C4A27"; safetyShort = L("要留意（", "Warnings (") + warnings + L(" 项）", ")");
        }
        else
        {
            safetyFg = "#8FD3A9"; safetyBg = "#14261D"; safetyBorder = "#2F5A44"; safetyShort = L("正常 · 通过 ", "Passed · ") + oks + L(" 项", " checks");
        }

        var content = new StackPanel();
        content.Children.Add(ShellOverline(L("当前整合包", "Active playset")));
        var title = Txt(activeTitle, 28, "#F7F3E8");
        title.FontWeight = FontWeights.Bold;
        title.Margin = new Thickness(0, 0, 0, 6);
        content.Children.Add(title);
        var sub = Txt(subtitle, 13, "#D3DED3");
        sub.MaxWidth = 620;
        sub.HorizontalAlignment = HorizontalAlignment.Left;
        sub.Margin = new Thickness(0, 0, 0, 12);
        content.Children.Add(sub);

        var pills = new WrapPanel { Orientation = Orientation.Horizontal };
        if (managed)
        {
            pills.Children.Add(ShellPill(L("已启用 ", "Enabled: ") + enabled + " / " + total + L(" 个模组", " mods"), "#DDE7DE", "#1B2A22", "#355043"));
            pills.Children.Add(ShellPill(errors + warnings == 0 ? L("可以启动", "Ready") : safetyShort, safetyFg, safetyBg, safetyBorder));
            if (M.S.Multiplayer) pills.Children.Add(ShellPill(L("联机检查已开启", "Co-op checks on"), "#DDE7DE", "#1B2A22", "#355043"));
            content.Children.Add(pills);
        }

        var actions = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        if (managed)
        {
            Brush launchForeground = ShellBrush(_shellBusy ? "#5A4A2E" : "#241808");
            var launch = new Button
            {
                Content = ShellLaunchContent(_shellBusy ? L("正在启动…", "Launching…") : L("启动 Darkwood", "Launch Darkwood"), launchForeground),
                Background = ShellBrush("#E8B45A"),
                Foreground = launchForeground,
                BorderBrush = ShellBrush("#F5D28F"),
                BorderThickness = new Thickness(1),
                FontSize = 17,
                FontWeight = FontWeights.Bold,
                Height = 54,
                MinWidth = 232,
                MinHeight = 54,
                Padding = new Thickness(26, 0, 26, 0),
                Cursor = Cursors.Hand,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                IsEnabled = !_shellBusy,
                Margin = new Thickness(0, 0, 10, 10)
            };
            launch.Effect = new DropShadowEffect
            {
                Color = Color.FromRgb(0xE8, 0xB4, 0x5A),
                BlurRadius = 26,
                ShadowDepth = 0,
                Opacity = 0.38
            };
            launch.Click += (_, __) => StartGame();
            actions.Children.Add(launch);
            actions.Children.Add(ShellHeroSecondaryBtn(L("选择要用的模组", "Choose mods"), () => ShowPage("mods")));
            actions.Children.Add(ShellHeroSecondaryBtn(L("切换整合包", "Switch playset"), () => ShowPage("profiles")));
        }
        else
        {
            Button start = Btn(L("下一步：开始管理游戏", "Next: start managing"), () => ShowPage("settings"), true);
            start.Height = 46;
            start.MinHeight = 46;
            start.FontSize = 14.5;
            start.FontWeight = FontWeights.SemiBold;
            start.Padding = new Thickness(20, 0, 20, 0);
            start.Margin = new Thickness(0, 4, 10, 10);
            actions.Children.Add(start);
            actions.Children.Add(ShellHeroSecondaryBtn(L("查看体检结果", "Health Check"), () => ShowPage("doctor")));
        }
        content.Children.Add(actions);
        if (!string.IsNullOrEmpty(currentError))
        {
            var err = Txt(L("读取当前整合包失败：", "Cannot read playset: ") + currentError, 12, "#F29A8F");
            err.Margin = new Thickness(0, 8, 0, 0);
            content.Children.Add(err);
        }
        return ShellHeroFrame(content, 300);
    }

    private static StackPanel ShellLaunchContent(string text, Brush foreground)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var triangle = new ShapePolygon
        {
            Points = new PointCollection { new Point(0, 0), new Point(0, 13), new Point(11, 6.5) },
            Fill = foreground,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 1, 10, 0)
        };
        panel.Children.Add(triangle);
        panel.Children.Add(new TextBlock
        {
            Text = text ?? "",
            Foreground = foreground,
            FontSize = 17,
            FontWeight = FontWeights.Bold,
            FontFamily = ShellUiFont,
            VerticalAlignment = VerticalAlignment.Center
        });
        return panel;
    }

    private Button ShellHeroSecondaryBtn(string text, Action click)
    {
        Button button = Btn(text, click, false);
        button.Background = ShellBrush("#1D2D24");
        button.BorderBrush = ShellBrush("#3E5B4B");
        button.Foreground = ShellBrush("#ECEAE3");
        button.Height = 46;
        button.MinHeight = 46;
        button.Padding = new Thickness(18, 0, 18, 0);
        button.Margin = new Thickness(0, 4, 10, 10);
        return button;
    }

    private StackPanel ShellOverline(string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        row.Children.Add(new Border
        {
            Width = 20,
            Height = 2,
            CornerRadius = new CornerRadius(1),
            Background = ShellBrush("#E8B45A"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        });
        TextBlock label = Txt(text, 11, "#E8B45A");
        label.FontWeight = FontWeights.SemiBold;
        label.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(label);
        return row;
    }

    private Border ShellPill(string text, string fg, string bg, string border)
    {
        var label = new TextBlock
        {
            Text = text ?? "",
            Foreground = ShellBrush(fg),
            FontSize = 12,
            FontFamily = ShellUiFont,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 300
        };
        ToolTipService.SetToolTip(label, text ?? "");
        return new Border
        {
            Background = ShellBrush(bg),
            BorderBrush = ShellBrush(border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(11, 5, 11, 5),
            Margin = new Thickness(0, 0, 8, 8),
            Child = label
        };
    }

    private Border ShellQuickActionsCard()
    {
        var panel = new StackPanel();
        panel.Children.Add(ShellCardHeader(L("添加模组", "Add mods"), L("下载的 ZIP 直接选，解压过就选文件夹。确认后会加入当前整合包。", "Select a ZIP or an extracted mod folder.")));
        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(ShellActionBtn(L("选择 ZIP 文件", "Select ZIP"), () => ImportMod(true), false));
        row.Children.Add(ShellActionBtn(L("选择文件夹", "Select folder"), () => ImportMod(false), false));
        row.Children.Add(ShellActionBtn(L("从 MOD 库添加", "Add from library"), () => ShowPage("store"), false));
        panel.Children.Add(row);
        Border card = Card(panel);
        card.Margin = new Thickness(0, 0, 0, 16);
        return card;
    }

    private Button ShellActionBtn(string text, Action click, bool primary)
    {
        Button button = Btn(text, click, primary);
        button.Margin = new Thickness(0, 0, 10, 10);
        return button;
    }

    private UIElement ShellOverviewRow(bool managed, Profile? current, string currentError, int enabled, int total, int errors, int warnings, int oks, List<Finding> findings)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 16) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Border leftCard = Card(ShellPlaysetSummary(managed, current, currentError, enabled, total));
        leftCard.Margin = new Thickness(0);
        Border rightCard = Card(ShellSafetySummary(managed, errors, warnings, oks, findings));
        rightCard.Margin = new Thickness(0);
        grid.Children.Add(leftCard);
        Grid.SetColumn(leftCard, 0);
        grid.Children.Add(rightCard);
        Grid.SetColumn(rightCard, 2);
        return grid;
    }

    private StackPanel ShellPlaysetSummary(bool managed, Profile? current, string currentError, int enabled, int total)
    {
        var panel = new StackPanel();
        panel.Children.Add(ShellCardHeader(L("当前整合包概览", "Playset overview"), L("当前正在使用的整合包", "Currently active")));
        string title = managed
            ? (current != null && !string.IsNullOrWhiteSpace(current.Name) ? current.Name : (string.IsNullOrWhiteSpace(M.S.Active) ? L("还没有当前整合包", "No active playset") : M.S.Active))
            : L("还没开始管理游戏", "Not managed yet");
        var name = Txt(title, 20, "#F5F1E5");
        name.FontWeight = FontWeights.Bold;
        name.Margin = new Thickness(0, 0, 0, 12);
        panel.Children.Add(name);

        panel.Children.Add(ShellKv(L("启用模组", "Enabled mods"), managed && current != null ? enabled + " / " + total + L("（启用 / 总数）", "(enabled / total)") : L("还没有整合包", "No playsets")));
        panel.Children.Add(ShellKv(L("保存方式", "Storage"), managed ? (M.S.ForceCopy ? L("复制方式", "Copy") : L("链接方式", "Link")) : L("开始管理后生效", "Applies after setup")));
        panel.Children.Add(ShellKv(L("联机", "Multiplayer"), M.S.Multiplayer ? L("已开启", "On") : L("关闭（单机）", "Off (solo)")));
        string previous = M.S.Previous ?? "";
        panel.Children.Add(ShellKv(L("上一整合包", "Previous playset"), string.IsNullOrWhiteSpace(previous) ? L("无", "None") : previous));

        if (!string.IsNullOrEmpty(currentError))
        {
            TextBlock err = Txt(L("读取当前整合包失败：", "Cannot read playset: ") + currentError, 12, "#F29A8F");
            err.Margin = new Thickness(0, 4, 0, 8);
            panel.Children.Add(err);
        }

        if (!managed)
        {
            TextBlock note = Txt(L("还没开始管理游戏。请到“设置”确认并开始管理；第一次会先备份并保留现有模组。", "Open Settings to start managing Darkwood."), 12.5, "#C9D5CB");
            note.Margin = new Thickness(0, 6, 0, 10);
            panel.Children.Add(note);
            var row = new WrapPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(ShellActionBtn(L("前往设置并开始管理", "Open Settings"), () => ShowPage("settings"), true));
            row.Children.Add(ShellActionBtn(L("查看体检结果", "Health Check"), () => ShowPage("doctor"), false));
            panel.Children.Add(row);
        }
        else
        {
            var row = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            row.Children.Add(ShellActionBtn(L("管理整合包", "Playsets"), () => ShowPage("profiles"), false));
            row.Children.Add(ShellActionBtn(L("打开 MOD", "Open MOD"), () => ShowPage("mods"), false));
            row.Children.Add(ShellActionBtn(L("存档备份", "Save backups"), () => ShowPage("saves"), false));
            panel.Children.Add(row);
        }
        return panel;
    }

    private StackPanel ShellSafetySummary(bool managed, int errors, int warnings, int oks, List<Finding> findings)
    {
        var panel = new StackPanel();
        panel.Children.Add(ShellCardHeader(L("安全状态", "Health"), L("体检结果", "Check results")));
        string statusTitle;
        string statusFg;
        if (!managed)
        {
            statusTitle = L("还没开始管理", "Not managed");
            statusFg = errors > 0 ? "#F29A8F" : "#F0C575";
        }
        else if (errors > 0)
        {
            statusTitle = L("需要处理", "Action needed");
            statusFg = "#F29A8F";
        }
        else if (warnings > 0)
        {
            statusTitle = L("有待留意", "Warnings");
            statusFg = "#F0C575";
        }
        else
        {
            statusTitle = L("状态良好", "Healthy");
            statusFg = "#8FD3A9";
        }
        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        statusRow.Children.Add(new ShapeEllipse
        {
            Width = 10,
            Height = 10,
            Fill = ShellBrush(statusFg),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        });
        TextBlock statusText = Txt(statusTitle, 20, statusFg);
        statusText.FontWeight = FontWeights.Bold;
        statusText.VerticalAlignment = VerticalAlignment.Center;
        statusRow.Children.Add(statusText);
        panel.Children.Add(statusRow);

        TextBlock stats = Txt(L("需处理 ", "Errors: ") + errors + L(" · 留意 ", " · Warnings: ") + warnings + L(" · 正常 ", " · Passed: ") + oks, 12, "#97A79B");
        stats.Margin = new Thickness(0, 0, 0, 10);
        panel.Children.Add(stats);

        string lastError = M.S.LastError ?? "";
        if (!string.IsNullOrWhiteSpace(lastError))
        {
            TextBlock last = Txt(L("上次启动出错：", "Last launch error: ") + lastError, 12, "#F0C575");
            last.Margin = new Thickness(0, 0, 0, 8);
            panel.Children.Add(last);
        }
        if (!string.IsNullOrWhiteSpace(_shellNoticeError))
        {
            TextBlock noticeErr = Txt(L("读取上次退出状态失败：", "Failed to read exit status: ") + _shellNoticeError, 12, "#F0C575");
            noticeErr.Margin = new Thickness(0, 0, 0, 8);
            panel.Children.Add(noticeErr);
        }

        int issues = 0;
        int shown = 0;
        foreach (Finding finding in findings)
        {
            string level = (finding.Level ?? "").Trim().ToLowerInvariant();
            if (level != "error" && level != "warning") continue;
            issues++;
            if (shown >= 3) continue;
            string message = Diagnostic(finding.Message);
            TextBlock line = Txt("• " + message, 12, level == "error" ? "#F29A8F" : "#F0C575");
            line.Margin = new Thickness(0, 0, 0, 5);
            panel.Children.Add(line);
            shown++;
        }
        if (issues > shown)
        {
            TextBlock more = Txt(L("还有 ", "See Health Check for ") + (issues - shown) + L(" 项，请到“安全体检”查看。", " more."), 11.5, "#97A79B");
            more.Margin = new Thickness(0, 0, 0, 8);
            panel.Children.Add(more);
        }
        if (issues == 0)
        {
            TextBlock clean = Txt(L("检查没有发现需要处理的问题。", "No issues found."), 12.5, "#8FD3A9");
            clean.Margin = new Thickness(0, 0, 0, 10);
            panel.Children.Add(clean);
        }

        var row = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        row.Children.Add(ShellActionBtn(L("查看体检结果", "Health Check"), () => ShowPage("doctor"), false));
        if (errors > 0 || warnings > 0)
            row.Children.Add(ShellActionBtn(L("查看日志", "Logs"), () => ShowPage("logs"), false));
        panel.Children.Add(row);
        return panel;
    }

    private Border ShellModsPreviewCard(bool managed, Profile? current, string currentError)
    {
        var panel = new StackPanel();
        if (!managed)
        {
            panel.Children.Add(ShellCardHeader(L("开始管理后的模组", "Your mods after setup"), L("现有模组会先备份并保留为一个整合包", "Existing mods will be backed up as a playset")));
            TextBlock text = Txt(L("开始管理时，会先备份并原样保留你现有的模组和设置，不会删除原模组；之后可在这里查看它们。", "DMM backs up your current mods and configuration before creating your first playset."), 13, "#C9D5CB");
            text.Margin = new Thickness(0, 0, 0, 12);
            panel.Children.Add(text);
            var row = new WrapPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(ShellActionBtn(L("前往设置并开始管理", "Open Settings"), () => ShowPage("settings"), true));
            row.Children.Add(ShellActionBtn(L("查看体检结果", "Health Check"), () => ShowPage("doctor"), false));
            panel.Children.Add(row);
            return Card(panel);
        }
        if (!string.IsNullOrEmpty(currentError) || current == null)
        {
            panel.Children.Add(ShellCardHeader(L("当前整合包内容", "Playset contents"), L("读不到当前整合包", "Cannot read playset")));
            TextBlock text = Txt(string.IsNullOrEmpty(currentError) ? L("已经开始管理，但没有找到当前整合包。请到“整合包”页切换或恢复一个整合包。", "No active playset found. Check Settings or Logs.") : L("读取当前整合包失败：", "Cannot read playset: ") + currentError, 13, "#F29A8F");
            text.Margin = new Thickness(0, 0, 0, 12);
            panel.Children.Add(text);
            var row = new WrapPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(ShellActionBtn(L("管理整合包", "Playsets"), () => ShowPage("profiles"), true));
            row.Children.Add(ShellActionBtn(L("查看日志", "Logs"), () => ShowPage("logs"), false));
            panel.Children.Add(row);
            return Card(panel);
        }

        var ordered = new List<Mod>();
        if (current.Mods != null)
        {
            foreach (Mod mod in current.Mods)
            {
                if (mod != null && mod.Enabled) ordered.Add(mod);
            }
            foreach (Mod mod in current.Mods)
            {
                if (mod != null && !mod.Enabled) ordered.Add(mod);
            }
        }
        if (ordered.Count == 0)
        {
            panel.Children.Add(ShellCardHeader(L("当前整合包暂无模组", "No mods in this playset"), L("整合包“", "Playset “") + current.Name + L("”为空", "” is empty")));
            TextBlock text = Txt(L("点下面的按钮导入 ZIP 或文件夹，或到 MOD 页启用已有模组。启用后的模组会检查后加入当前整合包。", "Import a ZIP or folder, or add mods from your library."), 13, "#C9D5CB");
            text.Margin = new Thickness(0, 0, 0, 12);
            panel.Children.Add(text);
            var row = new WrapPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(ShellActionBtn(L("导入 ZIP 模组", "Import ZIP"), () => ImportMod(true), true));
            row.Children.Add(ShellActionBtn(L("导入文件夹模组", "Import folder"), () => ImportMod(false), false));
            row.Children.Add(ShellActionBtn(L("打开 MOD", "Open MOD"), () => ShowPage("mods"), false));
            panel.Children.Add(row);
            return Card(panel);
        }

        int enabledCount = 0;
        foreach (Mod mod in ordered) if (mod.Enabled) enabledCount++;
        panel.Children.Add(ShellCardHeader(L("当前整合包内容", "Playset contents"), L("启用 ", "Enabled: ") + enabledCount + L(" 个 · 共 ", " / ") + ordered.Count + L(" 个模组", " mods")));
        int rendered = 0;
        foreach (Mod mod in ordered)
        {
            if (rendered >= 8) break;
            if (rendered > 0)
                panel.Children.Add(new Border { Height = 1, Background = ShellBrush("#23342B"), Margin = new Thickness(0, 9, 0, 9) });
            panel.Children.Add(ShellModRow(mod));
            rendered++;
        }
        if (ordered.Count > 8)
        {
            TextBlock more = Txt(L("仅显示前 8 项，共 ", "Showing first 8 of ") + ordered.Count + L(" 项。", " items."), 11.5, "#97A79B");
            more.Margin = new Thickness(0, 8, 0, 0);
            panel.Children.Add(more);
        }
        var actions = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        actions.Children.Add(ShellActionBtn(L("打开 MOD", "Open MOD"), () => ShowPage("mods"), false));
        actions.Children.Add(ShellActionBtn(L("管理整合包", "Playsets"), () => ShowPage("profiles"), false));
        panel.Children.Add(actions);
        return Card(panel);
    }

    private UIElement ShellModRow(Mod mod)
    {
        var panel = new StackPanel();
        var head = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        head.Children.Add(new Border
        {
            Background = ShellBrush(mod.Enabled ? "#14261D" : "#202923"),
            BorderBrush = ShellBrush(mod.Enabled ? "#2F5A44" : "#3A4A40"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 8, 4),
            Child = new TextBlock
            {
                Text = mod.Enabled ? L("启用", "Enable") : L("禁用", "Disable"),
                FontSize = 11,
                Foreground = ShellBrush(mod.Enabled ? "#8FD3A9" : "#A9B7AC"),
                FontFamily = ShellUiFont
            }
        });
        TextBlock name = Txt(PlaysetDisplayModName(mod, mod.Id), 14, "#F1EDE2");
        name.FontWeight = FontWeights.SemiBold;
        name.Margin = new Thickness(0, 0, 8, 4);
        head.Children.Add(name);
        if (!string.IsNullOrWhiteSpace(mod.Version))
        {
            TextBlock version = Txt("v" + mod.Version, 11.5, "#97A79B");
            version.LineHeight = 18;
            version.Margin = new Thickness(0, 2, 8, 4);
            head.Children.Add(version);
        }
        if (!string.IsNullOrWhiteSpace(mod.Author))
        {
            TextBlock author = Txt(L("作者 ", "Author: ") + mod.Author, 11.5, "#97A79B");
            author.LineHeight = 18;
            author.Margin = new Thickness(0, 2, 8, 4);
            head.Children.Add(author);
        }
        panel.Children.Add(head);

        string tags = ShellJoinTags(mod.Tags);
        if (tags.Length > 0)
        {
            TextBlock tagLine = Txt(tags, 11.5, "#D9B36C");
            tagLine.Margin = new Thickness(0, 0, 0, 3);
            panel.Children.Add(tagLine);
        }
        if (!string.IsNullOrWhiteSpace(mod.Description))
        {
            TextBlock desc = Txt(ShellShorten(mod.Description, 150), 12.3, "#C9D5CB");
            panel.Children.Add(desc);
        }
        return panel;
    }

    private UIElement ShellCrashCard()
    {
        var panel = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        head.Children.Add(new ShapeEllipse
        {
            Width = 10,
            Height = 10,
            Fill = ShellBrush("#F29A8F"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        });
        TextBlock title = Txt(L("检测到上次游戏异常退出", "Last session ended unexpectedly"), 16, "#F4B3A9");
        title.FontWeight = FontWeights.SemiBold;
        title.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(title);
        panel.Children.Add(head);

        TextBlock notice = Txt(_shellCrashNotice, 12.5, "#F0D5CE");
        notice.Margin = new Thickness(0, 0, 0, 10);
        panel.Children.Add(notice);
        TextBlock desc = Txt(L("你可以新建并切换到一个不含模组的空整合包来启动，或恢复上一整合包。切换时会检查配置并备份存档。", "Try launching with an empty playset. Your current playset will be kept."), 12.5, "#D3DED3");
        desc.Margin = new Thickness(0, 0, 0, 12);
        panel.Children.Add(desc);

        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(ShellActionBtn(L("使用空整合包", "Use empty playset"), () => ShellUseEmptyProfile(), false));
        Button previous = ShellActionBtn(L("恢复上一整合包", "Restore previous"), () => ShellUsePreviousProfile(), true);
        if (!ShellHasPrevious())
        {
            previous.IsEnabled = false;
            ToolTipService.SetToolTip(previous, L("没有可恢复的上一整合包。", "No previous playset available."));
        }
        row.Children.Add(previous);
        row.Children.Add(ShellActionBtn(L("暂不处理", "Later"), () =>
        {
            _shellCrashCardDismissed = true;
            RefreshView();
        }, false));
        panel.Children.Add(row);

        return new Border
        {
            Background = ShellBrush("#241714"),
            BorderBrush = ShellBrush("#6A3A32"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18),
            Margin = new Thickness(0, 0, 0, 16),
            Child = panel
        };
    }

    // ---------------------------------------------------------------------
    // 首次配置引导
    // ---------------------------------------------------------------------
    private UIElement ShellGuide()
    {
        var page = new StackPanel { Orientation = Orientation.Vertical };

        var heroContent = new StackPanel();
        heroContent.Children.Add(ShellOverline(L("首次设置 · 3 步开始管理", "Setup · 3 steps")));
        TextBlock heroTitle = Txt(L("选好游戏和存档文件夹，3 步开始管理模组", "Choose game and save folders"), 27, "#F7F3E8");
        heroTitle.FontWeight = FontWeights.Bold;
        heroTitle.Margin = new Thickness(0, 0, 0, 8);
        heroContent.Children.Add(heroTitle);
        TextBlock heroSub = Txt(L("先找游戏，再找存档。原来装好的模组会保留。", "Locate Darkwood and its saves. Existing mods will be preserved."), 13, "#D3DED3");
        heroSub.MaxWidth = 580;
        heroSub.HorizontalAlignment = HorizontalAlignment.Left;
        heroSub.Margin = new Thickness(0, 0, 0, 12);
        heroContent.Children.Add(heroSub);
        var pills = new WrapPanel { Orientation = Orientation.Horizontal };
        pills.Children.Add(ShellPill(L("只读检查", "Read-only check"), "#DDE7DE", "#1B2A22", "#355043"));
        pills.Children.Add(ShellPill(L("不自动启动游戏", "No auto-launch"), "#DDE7DE", "#1B2A22", "#355043"));
        pills.Children.Add(ShellPill(L("不改动游戏和存档", "Game and saves unchanged"), "#DDE7DE", "#1B2A22", "#355043"));
        pills.Children.Add(ShellPill(L("之后可在“设置”里修改", "Editable in Settings"), "#DDE7DE", "#1B2A22", "#355043"));
        heroContent.Children.Add(pills);
        page.Children.Add(ShellHeroFrame(heroContent, 250));

        // 步骤 01：游戏目录
        var gameBox = new TextBox
        {
            Text = _shellGuideGame ?? "",
            MinHeight = 38,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        gameBox.TextChanged += (_, __) => { _shellGuideGame = gameBox.Text ?? ""; };
        var gameRow = ShellPathEditor(
            gameBox,
            Btn(L("选择文件夹…", "Browse…"), () => ShellGuidePickFolder(true), false),
            Btn(L("自动查找", "Auto-detect"), () => ShellGuideAutoDetect(true), false)
        );
        page.Children.Add(ShellGuideStep(
            "01",
            L("选择游戏文件夹", "Select game folder"),
            L("选择包含 Darkwood.exe 的那个文件夹（通常在 Steam 的 Darkwood 文件夹里）。不确定可以点“自动查找”。", "Choose the folder containing Darkwood.exe."),
            gameRow));

        // 步骤 02：存档目录
        var savesBox = new TextBox
        {
            Text = _shellGuideSaves ?? "",
            MinHeight = 38,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        savesBox.TextChanged += (_, __) => { _shellGuideSaves = savesBox.Text ?? ""; };
        var savesRow = ShellPathEditor(
            savesBox,
            Btn(L("选择文件夹…", "Browse…"), () => ShellGuidePickFolder(false), false),
            Btn(L("填入默认位置", "Use default"), () => ShellGuideAutoDetect(false), false)
        );
        page.Children.Add(ShellGuideStep(
            "02",
            L("确认存档文件夹", "Confirm save folder"),
            L("点“填入默认位置”，确认末尾是 1_4Save，里面通常有 prof1 等文件夹。找不到时先用原版游戏创建存档。", "Check that the path ends in 1_4Save."),
            savesRow));

        // 步骤 03：部署方式
        var modePanel = new StackPanel();
        var copyBox = new CheckBox
        {
            Content = L("使用复制方式（不创建链接；兼容性更好，切换稍慢）", "Copy files (no links, slower switching)"),
            IsChecked = _shellGuideCopy,
            Foreground = ShellBrush("#ECEAE3"),
            Margin = new Thickness(0, 0, 0, 10)
        };
        TextBlock modeDesc = Txt(ShellGuideModeText(_shellGuideCopy), 12.5, "#C9D5CB");
        copyBox.Checked += (_, __) =>
        {
            _shellGuideCopy = true;
            modeDesc.Text = ShellGuideModeText(true);
        };
        copyBox.Unchecked += (_, __) =>
        {
            _shellGuideCopy = false;
            modeDesc.Text = ShellGuideModeText(false);
        };
        modePanel.Children.Add(copyBox);
        modePanel.Children.Add(ShellFold(L("高级：复制方式和链接方式有什么区别", "Advanced: copies vs. links"), modeDesc));
        page.Children.Add(ShellGuideStep(
            "03",
            L("保存方式（一般保持默认）", "Storage mode"),
            L("不确定就保持默认；如果之前用链接方式出过问题，再勾选复制方式。", "Keep the default unless links cause problems."),
            modePanel));

        // 保存动作
        var actions = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        var saveBtn = Btn(L("保存并进入下一步", "Save and continue"), () => ShellGuideSave(), true);
        saveBtn.MinHeight = 42;
        saveBtn.Padding = new Thickness(22, 10, 22, 10);
        saveBtn.FontSize = 14;
        saveBtn.Margin = new Thickness(0, 0, 10, 10);
        var resetBtn = Btn(L("清空输入", "Clear"), () =>
        {
            _shellGuideGame = "";
            _shellGuideSaves = "";
            _shellGuideCopy = false;
            RefreshView();
        }, false);
        resetBtn.Margin = new Thickness(0, 0, 10, 10);
        actions.Children.Add(saveBtn);
        actions.Children.Add(resetBtn);
        page.Children.Add(actions);

        TextBlock note = Txt(L("现在只保存路径。下一步在“设置”里点“开始管理”。", "This saves paths only. Start managing the game in Settings."), 12, "#97A79B");
        note.Margin = new Thickness(0, 4, 0, 0);
        page.Children.Add(note);
        return page;
    }

    private static string ShellGuideModeText(bool copyMode)
    {
        return copyMode
            ? L("复制到游戏目录。切换会稍慢，适合无法使用链接的磁盘。", "Copies files into the game folder. Slower but works without links.")
            : L("推荐保留默认选项。切换整合包更快，不支持链接时会自动改用复制。", "Links allow faster switching. Use copies if links are unavailable.");
    }

    private Border ShellGuideStep(string number, string title, string description, UIElement body)
    {
        var panel = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        head.Children.Add(new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(8),
            Background = ShellBrush("#2A3B30"),
            BorderBrush = ShellBrush("#4C6A57"),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = number ?? "",
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = ShellBrush("#E8B45A"),
                FontFamily = ShellUiFont,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        });
        TextBlock titleText = Txt(title ?? "", 16, "#F4F0E4");
        titleText.FontWeight = FontWeights.SemiBold;
        titleText.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(titleText);
        panel.Children.Add(head);

        if (!string.IsNullOrWhiteSpace(description))
        {
            TextBlock desc = Txt(description!, 12.5, "#A9B8AC");
            desc.Margin = new Thickness(0, 0, 0, 10);
            panel.Children.Add(desc);
        }
        if (body != null)
        {
            if (body is FrameworkElement fe && fe.Margin.Equals(default(Thickness)))
                fe.Margin = new Thickness(0);
            panel.Children.Add(body);
        }
        Border card = Card(panel);
        card.Margin = new Thickness(0, 0, 0, 12);
        return card;
    }

    private UIElement ShellPathEditor(TextBox box, params UIElement[] buttons)
    {
        box.Margin = new Thickness(0);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(box);
        Grid.SetColumn(box, 0);

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        if (buttons != null)
        {
            foreach (UIElement button in buttons)
            {
                if (button == null) continue;
                if (button is FrameworkElement fe)
                {
                    fe.Margin = new Thickness(0, 0, 6, 0);
                    fe.VerticalAlignment = VerticalAlignment.Center;
                }
                buttonPanel.Children.Add(button);
            }
        }
        grid.Children.Add(buttonPanel);
        Grid.SetColumn(buttonPanel, 1);
        return grid;
    }

    private StackPanel ShellFold(string title, UIElement content)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 10) };
        var body = new Border
        {
            Child = content,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 8, 0, 0)
        };
        bool expanded = false;
        Button toggle = Btn("▸ " + title, () => { }, false);
        toggle.HorizontalAlignment = HorizontalAlignment.Left;
        toggle.Padding = new Thickness(12, 6, 12, 6);
        toggle.MinHeight = 32;
        toggle.FontSize = 12.5;
        toggle.Click += (_, __) =>
        {
            expanded = !expanded;
            body.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            toggle.Content = (expanded ? "▾ " : "▸ ") + title;
        };
        panel.Children.Add(toggle);
        panel.Children.Add(body);
        return panel;
    }

    private void ShellGuidePickFolder(bool game)
    {
        string? folder = Folder();
        if (string.IsNullOrWhiteSpace(folder)) return;
        if (game) _shellGuideGame = folder!;
        else _shellGuideSaves = folder!;
        RefreshView();
    }

    private void ShellGuideAutoDetect(bool game)
    {
        try
        {
            string detected = game ? Doctor.DetectGame() : ShellResolveDefaultSaves();
            if (game) _shellGuideGame = detected;
            else _shellGuideSaves = detected;
            ShellSetFeedback(game
                ? L("已找到游戏文件夹：", "Found game: ") + detected
                : L("已填入默认存档位置：", "Default saves: ") + detected + L("（请核对是否为 1_4Save 文件夹）", " (verify the 1_4Save folder)"), "success");
            RefreshView();
        }
        catch (Exception ex)
        {
            ShellSetFeedback((game ? L("没能自动找到游戏文件夹：", "Game not found: ") : L("没能填入默认存档位置：", "Cannot find saves: ")) + ShellErrorText(ex), "warning");
        }
    }

    private static string ShellResolveDefaultSaves()
    {
        string detected = (Doctor.DetectSaves() ?? "").Trim();
        if (detected.Length == 0) return detected;
        string trimmed = detected.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string leaf = "";
        try { leaf = Path.GetFileName(trimmed); } catch { leaf = ""; }
        if (string.Equals(leaf, "DARKWOOD", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(trimmed, "1_4Save");
        return detected;
    }

    private void ShellGuideSave()
    {
        string game = (_shellGuideGame ?? "").Trim();
        string saves = (_shellGuideSaves ?? "").Trim();
        if (game.Length == 0 || saves.Length == 0)
        {
            ShellSetFeedback(L("请先填写游戏文件夹与存档文件夹，再保存设置。", "Enter both folders before saving."), "warning");
            return;
        }
        string mode = _shellGuideCopy ? L("复制方式（不创建链接）", "Copy files") : L("链接方式（切换更快）", "Link files");
        if (!Confirm(L("请确认下面的设置：\n\n游戏文件夹：", "Confirm settings:\n\nGame: ") + game + L("\n存档文件夹：", "\nSaves: ") + saves + L("\n保存方式：", "\nStorage: ") + mode + L("\n\n这里只保存设置，不会启动游戏、不会改动游戏或存档，也还不会开始管理。保存后进入下一步；确认开始管理时，会先备份并保留你现有的模组。", "\n\nOnly settings will be saved. The game will not start.")))
            return;
        _shellGuideGame = game;
        _shellGuideSaves = saves;
        bool ok = false;
        Run(() =>
        {
            M.Configure(game, saves, _shellGuideCopy);
            ok = true;
        }, L("设置已保存。下一步：在“设置”页确认并开始管理游戏。", "Saved. Start managing Darkwood in Settings."));
        if (ok) ShowPage("settings");
    }

    // ---------------------------------------------------------------------
    // 手绘山林主视觉（矢量几何）
    // ---------------------------------------------------------------------
    private Border ShellHeroFrame(UIElement content, double minHeight)
    {
        var grid = new Grid
        {
            MinHeight = minHeight,
            ClipToBounds = true,
            Background = ShellBrush("#0B1410")
        };
        grid.Children.Add(ShellLandscape());
        var scrim = new Border
        {
            Background = ShellGradient(
                new Point(0, 0.5), new Point(1, 0.5),
                (0.0, "#F20C1511"), (0.42, "#D90C1511"), (0.72, "#730C1511"), (1.0, "#140C1511")),
            IsHitTestVisible = false
        };
        grid.Children.Add(scrim);
        var host = new Border
        {
            Padding = new Thickness(26, 24, 26, 24),
            Child = content,
            Background = Brushes.Transparent
        };
        grid.Children.Add(host);

        Action applyClip = () =>
        {
            double w = grid.ActualWidth;
            double h = grid.ActualHeight;
            if (w > 0 && h > 0)
                grid.Clip = new RectangleGeometry(new Rect(0, 0, w, h), 16, 16);
        };
        grid.SizeChanged += (_, __) => applyClip();
        grid.Loaded += (_, __) => applyClip();

        return new Border
        {
            CornerRadius = new CornerRadius(16),
            BorderBrush = ShellBrush("#355344"),
            BorderThickness = new Thickness(1),
            Background = ShellBrush("#0B1410"),
            Child = grid,
            Margin = new Thickness(0, 0, 0, 16),
            SnapsToDevicePixels = true
        };
    }

    private static UIElement ShellLandscape()
    {
        var canvas = new Canvas
        {
            Width = 900,
            Height = 320,
            Background = ShellGradient(
                new Point(0.5, 0), new Point(0.5, 1),
                (0.0, "#08120E"), (0.55, "#12231B"), (1.0, "#1D3328")),
            IsHitTestVisible = false
        };

        double[,] stars = new double[,]
        {
            { 52, 38, 2.0, 0.55 }, { 104, 72, 1.5, 0.35 }, { 150, 30, 1.8, 0.5 }, { 214, 64, 1.4, 0.4 },
            { 268, 28, 2.0, 0.6 }, { 330, 58, 1.4, 0.35 }, { 388, 34, 1.8, 0.5 }, { 452, 72, 1.5, 0.4 },
            { 510, 30, 2.0, 0.55 }, { 566, 62, 1.4, 0.35 }, { 602, 24, 1.6, 0.45 }, { 770, 44, 2.0, 0.5 },
            { 812, 84, 1.5, 0.4 }, { 848, 36, 1.8, 0.5 }, { 874, 108, 1.4, 0.35 }, { 736, 120, 1.5, 0.3 },
            { 28, 118, 1.6, 0.35 }, { 470, 112, 1.4, 0.3 }
        };
        for (int i = 0; i < stars.GetLength(0); i++)
        {
            var star = new ShapeEllipse
            {
                Width = stars[i, 2],
                Height = stars[i, 2],
                Fill = ShellBrush("#DCEBDD"),
                Opacity = stars[i, 3]
            };
            Canvas.SetLeft(star, stars[i, 0]);
            Canvas.SetTop(star, stars[i, 1]);
            canvas.Children.Add(star);
        }

        var glow = new ShapeEllipse { Width = 150, Height = 150, Fill = ShellMoonGlow() };
        Canvas.SetLeft(glow, 596);
        Canvas.SetTop(glow, -6);
        canvas.Children.Add(glow);
        var moon = new ShapeEllipse { Width = 58, Height = 58, Fill = ShellBrush("#F4E8C5") };
        Canvas.SetLeft(moon, 642);
        Canvas.SetTop(moon, 40);
        canvas.Children.Add(moon);
        ShellAddMoonCrater(canvas, 655, 52, 13, 0.45);
        ShellAddMoonCrater(canvas, 671, 71, 9, 0.4);
        ShellAddMoonCrater(canvas, 660, 79, 6, 0.35);

        // 远山
        canvas.Children.Add(ShellPoly("M 0,320 L 0,214 L 62,190 L 118,206 L 196,160 L 262,194 L 322,174 L 402,208 L 468,168 L 548,200 L 628,156 L 704,192 L 776,170 L 846,200 L 900,184 L 900,320 Z", "#1B3027"));
        ShellAddMist(canvas, 30, 186, 360, 52, 0.05);
        ShellAddMist(canvas, 470, 196, 380, 46, 0.06);

        // 中景山脊与远处松林
        canvas.Children.Add(ShellPoly("M 0,320 L 0,246 L 74,222 L 146,244 L 226,206 L 306,240 L 386,218 L 466,248 L 546,214 L 626,242 L 706,208 L 786,238 L 856,222 L 900,240 L 900,320 Z", "#14251E"));
        (double X, double Y, double H)[] farTrees = new (double X, double Y, double H)[]
        {
            (72, 262, 46), (96, 258, 60), (122, 264, 42), (166, 258, 36),
            (334, 246, 48), (358, 242, 64), (386, 246, 44),
            (560, 242, 52), (588, 238, 68), (618, 244, 46),
            (742, 242, 50), (770, 238, 64), (798, 246, 42), (884, 236, 44)
        };
        foreach ((double X, double Y, double H) tree in farTrees)
            ShellAddPine(canvas, tree.X, tree.Y, tree.H, "#10201A");
        ShellAddMist(canvas, 240, 232, 520, 50, 0.07);
        ShellAddMist(canvas, 0, 250, 300, 40, 0.05);
        ShellAddMist(canvas, 600, 256, 300, 40, 0.05);

        // 近景山脊与两侧松林
        canvas.Children.Add(ShellPoly("M 0,320 L 0,288 L 96,274 L 210,286 L 330,268 L 460,282 L 590,264 L 700,280 L 810,268 L 900,278 L 900,320 Z", "#0D1A14"));
        (double X, double Y, double H)[] nearTrees = new (double X, double Y, double H)[]
        {
            (26, 310, 92), (50, 314, 120), (78, 306, 80), (104, 318, 138), (132, 308, 100), (160, 316, 74),
            (470, 294, 58), (496, 298, 72),
            (686, 300, 66), (716, 306, 92), (744, 312, 128), (776, 304, 98), (806, 316, 146), (836, 308, 112), (864, 320, 84), (886, 312, 66)
        };
        foreach ((double X, double Y, double H) tree in nearTrees)
            ShellAddPine(canvas, tree.X, tree.Y, tree.H, "#08120E");

        // 树雾：低透明度椭圆雾带与贴地雾气流线
        ShellAddMist(canvas, 0, 290, 420, 34, 0.05);
        ShellAddMist(canvas, 360, 302, 480, 28, 0.06);
        var fog = new ShapePath
        {
            Data = Geometry.Parse("M 0,286 C 150,268 260,300 420,284 C 560,270 700,296 900,276 L 900,320 L 0,320 Z"),
            Fill = ShellGradient(
                new Point(0.5, 0), new Point(0.5, 1),
                (0.0, "#00B9D3C4"), (0.55, "#24B9D3C4"), (1.0, "#05B9D3C4"))
        };
        canvas.Children.Add(fog);

        return new Viewbox
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Child = canvas,
            IsHitTestVisible = false
        };
    }

    private static ShapePath ShellPoly(string data, string fill)
    {
        return new ShapePath
        {
            Data = Geometry.Parse(data),
            Fill = ShellBrush(fill),
            Stroke = null
        };
    }

    private static void ShellAddMoonCrater(Canvas canvas, double left, double top, double size, double opacity)
    {
        var crater = new ShapeEllipse
        {
            Width = size,
            Height = size,
            Fill = ShellBrush("#D9C99C"),
            Opacity = opacity
        };
        Canvas.SetLeft(crater, left);
        Canvas.SetTop(crater, top);
        canvas.Children.Add(crater);
    }

    private static void ShellAddMist(Canvas canvas, double left, double top, double width, double height, double opacity)
    {
        var mist = new ShapeEllipse
        {
            Width = width,
            Height = height,
            Fill = ShellBrush("#BBD6C6"),
            Opacity = opacity
        };
        Canvas.SetLeft(mist, left);
        Canvas.SetTop(mist, top);
        canvas.Children.Add(mist);
    }

    private static void ShellAddPine(Canvas canvas, double x, double groundY, double height, string color)
    {
        if (height <= 0) return;
        SolidColorBrush brush = ShellBrush(color);
        double trunkWidth = Math.Max(2.0, height * 0.07);
        double trunkHeight = Math.Max(4.0, height * 0.12);
        var trunk = new ShapeRectangle { Width = trunkWidth, Height = trunkHeight, Fill = brush };
        Canvas.SetLeft(trunk, x - trunkWidth / 2.0);
        Canvas.SetTop(trunk, groundY - trunkHeight);
        canvas.Children.Add(trunk);

        // 三层错落树冠，构成手绘松树剪影
        AddTier(x, groundY - height, groundY - height * 0.46, height * 0.21);
        AddTier(x, groundY - height * 0.70, groundY - height * 0.24, height * 0.31);
        AddTier(x, groundY - height * 0.44, groundY - height * 0.06, height * 0.40);

        void AddTier(double centerX, double apexY, double baseY, double halfWidth)
        {
            var tier = new ShapePolygon
            {
                Points = new PointCollection
                {
                    new Point(centerX, apexY),
                    new Point(centerX - halfWidth, baseY),
                    new Point(centerX + halfWidth, baseY)
                },
                Fill = brush
            };
            canvas.Children.Add(tier);
        }
    }

    // ---------------------------------------------------------------------
    // 文本辅助
    // ---------------------------------------------------------------------
    private StackPanel ShellCardHeader(string title, string subtitle)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        TextBlock titleText = Txt(title ?? "", 16, "#F4F0E4");
        titleText.FontWeight = FontWeights.SemiBold;
        titleText.Margin = new Thickness(0, 0, 0, 3);
        panel.Children.Add(titleText);
        if (!string.IsNullOrWhiteSpace(subtitle))
            panel.Children.Add(Txt(subtitle!, 11.5, "#93A398"));
        return panel;
    }

    private UIElement ShellKv(string key, string value)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        TextBlock keyText = Txt(key ?? "", 12, "#93A398");
        keyText.Margin = new Thickness(0);
        TextBlock valueText = Txt(value ?? "", 12.5, "#DDE6DE");
        valueText.LineHeight = 19.5;
        valueText.Margin = new Thickness(0);
        grid.Children.Add(keyText);
        Grid.SetColumn(keyText, 0);
        grid.Children.Add(valueText);
        Grid.SetColumn(valueText, 1);
        return grid;
    }

    private static string ShellJoinTags(string[]? tags)
    {
        if (tags == null || tags.Length == 0) return "";
        var sb = new StringBuilder();
        int count = 0;
        foreach (string raw in tags)
        {
            string tag = (raw ?? "").Trim();
            if (tag.Length == 0) continue;
            if (count >= 6) break;
            if (sb.Length > 0) sb.Append(" · ");
            sb.Append(tag);
            count++;
        }
        if (count == tags.Length) return sb.ToString();
        return sb.ToString() + " …";
    }

    private static string ShellShorten(string? text, int max)
    {
        string value = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        if (max <= 0 || value.Length <= max) return value;
        return value.Substring(0, max) + "…";
    }
}
