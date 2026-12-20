using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;

namespace Rulidot.Samples.Android;

// Avalonia handles layout, dead keys and composition. Only committed text
// crosses the VM boundary. Editing/navigation still use Android key events.
internal sealed class AndroidKeyboard(AndroidWindow window, AndroidSession session, TextBlock preview)
    : TextInputMethodClient
{
    private const int MaxText = 16384;
    private string? _request;
    private long _requestedAt;

    public override Visual TextViewVisual => window.ScreenImage;
    public override bool SupportsPreedit => true;
    public override bool SupportsSurroundingText => false;
    public override string SurroundingText => "";
    public override TextSelection Selection { get => default; set { } }
    public override Rect CursorRectangle => new(12, Math.Max(0, window.ScreenImage.Bounds.Height - 44), 1, 22);

    public override void SetPreeditText(string? text)
    {
        preview.Text = text;
        preview.IsVisible = !string.IsNullOrEmpty(text);
        RaiseCursorRectangleChanged();
    }

    public override void SetPreeditText(string? text, int? cursorPos) => SetPreeditText(text);

    public void Cancel()
    {
        _request = null;
        SetPreeditText(null);
    }

    public void Commit(string? text)
    {
        SetPreeditText(null);
        if (string.IsNullOrEmpty(text)) return;
        if (text.Length > MaxText)
        {
            Console.Error.WriteLine($"Android input exceeds the {MaxText} UTF-16 code unit limit");
            return;
        }
        session.Send("TEXT " + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)));
    }

    public override void ExecuteContextMenuAction(ContextMenuAction action)
    {
        if (!window.ScreenImage.IsFocused || !session.HasKeyboard) return;
        switch (action)
        {
            case ContextMenuAction.Paste:
                Paste();
                break;
            case ContextMenuAction.Copy:
            case ContextMenuAction.Cut:
                _request = Guid.NewGuid().ToString("N");
                _requestedAt = Environment.TickCount64;
                session.Send((action == ContextMenuAction.Copy ? "COPY " : "CUT ") + _request);
                break;
            case ContextMenuAction.SelectAll:
                session.Send("KEY 29 4096");
                break;
        }
    }

    // No automatic clipboard synchronization in either direction.
    private async void Paste()
    {
        try
        {
            if (window.Clipboard is not { } clipboard) return;
            var text = await clipboard.TryGetTextAsync();
            if (window.ScreenImage.IsFocused) Commit(text);
        }
        catch (Exception) { Console.Error.WriteLine("Cannot read clipboard text"); }
    }

    public async void ReceiveSelection(string response)
    {
        if (_request == null || !response.StartsWith(_request + " ", StringComparison.Ordinal)) return;
        _request = null;
        if (!window.ScreenImage.IsFocused || Environment.TickCount64 - _requestedAt > 2000 ||
            window.Clipboard is not { } clipboard) return;
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(response[(response.IndexOf(' ') + 1)..]));
            if (text.Length is > 0 and <= MaxText) await clipboard.SetTextAsync(text);
        }
        catch (Exception) { Console.Error.WriteLine("Cannot write clipboard text"); }
    }

    public bool KeyDown(Key key, KeyModifiers modifiers)
    {
        if (preview.IsVisible || modifiers.HasFlag(KeyModifiers.Control | KeyModifiers.Alt)) return false;
        if (session.HasKeyboard && modifiers is KeyModifiers.Meta or KeyModifiers.Control)
        {
            var action = key switch
            {
                Key.V => ContextMenuAction.Paste, Key.C => ContextMenuAction.Copy,
                Key.X => ContextMenuAction.Cut, Key.A => ContextMenuAction.SelectAll,
                _ => (ContextMenuAction?)null
            };
            if (action.HasValue) { ExecuteContextMenuAction(action.Value); return true; }
        }
        var command = (modifiers & (KeyModifiers.Meta | KeyModifiers.Control)) != 0;
        // Leave operating system shortcuts (Cmd+Q, Cmd+Tab etc.) alone.
        if (modifiers.HasFlag(KeyModifiers.Meta) && key is not (Key.L or Key.F or Key.R or Key.Z
            or Key.Y or Key.A or Key.C or Key.V or Key.X or Key.Left or Key.Right or Key.Back)) return false;
        int code = key switch
        {
            Key.Escape => 4, Key.Home when modifiers == KeyModifiers.None => 3,
            Key.Home => 122, Key.End => 123, Key.PageUp => 92, Key.PageDown => 93,
            Key.F2 => 224, Key.F3 => 187,
            Key.Up => 19, Key.Down => 20, Key.Left => 21, Key.Right => 22,
            Key.Enter => 66, Key.Back => 67, Key.Delete => 112, Key.Tab => 61,
            // Legacy guest bundles only understand unmodified KEY commands.
            Key.Space when !session.HasText => 62,
            >= Key.A and <= Key.Z when command || !session.HasText => 29 + (key - Key.A),
            >= Key.D0 and <= Key.D9 when command || !session.HasText => 7 + (key - Key.D0),
            _ => 0
        };
        if (code == 0 || (!session.HasText && modifiers != KeyModifiers.None)) return false;
        int meta = (command ? 4096 : 0) | (modifiers.HasFlag(KeyModifiers.Shift) ? 1 : 0)
            | (modifiers.HasFlag(KeyModifiers.Alt) ? 2 : 0);
        session.Send(meta == 0 ? $"KEY {code}" : $"KEY {code} {meta}");
        return true;
    }
}
