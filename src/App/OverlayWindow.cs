using System.Windows;
using System.Windows.Controls;
using PhotoConsolidator.Core;

namespace PhotoConsolidator.App;

/// <summary>
/// The one floating window for summaries, choices, confirmations and results.
/// The main window never changes its layout to make room for any of these.
/// </summary>
public sealed class OverlayWindow : Window
{
    readonly AppState _state;
    readonly ContentControl _body = new();
    readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    Action? _onDismiss;
    bool _exiting;

    public OverlayWindow(Window owner, AppState state)
    {
        (Owner, _state) = (owner, state);
        ShowInTaskbar = false;
        (MinWidth, MinHeight) = (520, 320);
        (Width, Height) = (Math.Max(520, state.OverlayWidth), Math.Max(320, state.OverlayHeight));
        if (!double.IsNaN(state.OverlayLeft) && MainWindow.OnScreen(state.OverlayLeft, state.OverlayTop)) (Left, Top) = (state.OverlayLeft, state.OverlayTop);
        else WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(ForegroundProperty, "Ink");
        var dock = new DockPanel { Margin = new(12) };
        DockPanel.SetDock(_buttons, Dock.Bottom);
        _buttons.Margin = new(0, 10, 0, 0);
        dock.Children.Add(_buttons);
        dock.Children.Add(_body);
        Content = dock;
        Closing += (_, e) =>
        {
            if (_exiting) return;
            e.Cancel = true;
            Dismiss();
        };
        KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) Dismiss(); };
    }

    public object? Current => IsVisible ? _body.Content : null;

    /// <param name="onDismiss">Runs when the user closes the window without choosing; always the harmless option.</param>
    public void Present(string title, UIElement content, Action? onDismiss, params Button[] buttons)
    {
        Title = title;
        FontSize = _state.FontSize;
        _onDismiss = onDismiss;
        _body.Content = content;
        _buttons.Children.Clear();
        foreach (var b in buttons) _buttons.Children.Add(b);
        if (!IsVisible) Show(); else Activate();
    }

    public void Dismiss()
    {
        var act = _onDismiss;
        Finish();
        act?.Invoke();
    }

    /// <summary>Closes after a choice was made, without running the dismiss action.</summary>
    public void Finish()
    {
        _onDismiss = null;
        _body.Content = null;
        _buttons.Children.Clear();
        Remember();
        Hide();
        Owner?.Activate();
    }

    void Remember() => (_state.OverlayLeft, _state.OverlayTop, _state.OverlayWidth, _state.OverlayHeight) = (Left, Top, ActualWidth, ActualHeight);

    public void Exit() { if (IsVisible) Remember(); _exiting = true; Close(); }

    public static Button Button(string text, Action click, bool primary = false, bool enabled = true)
    {
        var b = new Button { Content = text, MinWidth = 90, IsEnabled = enabled };
        if (primary) b.SetResourceReference(StyleProperty, "Primary");
        b.Click += (_, _) => click();
        return b;
    }
}
