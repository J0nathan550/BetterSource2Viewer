using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace GUI.Utils;

public enum MessageIcon
{
    Info,
    Warning,
    Error,
    Question
}

public enum ConfirmButtons
{
    OkCancel,
    YesNo
}

public static class AppMessageDialogs
{
    public static async Task ShowMessageAsync(string message, string title, MessageIcon icon = MessageIcon.Info)
    {
        await ShowAsync(message, title, icon, [("OK", true)]).ConfigureAwait(true);
    }

    public static async Task<bool> ConfirmAsync(string message, string title, MessageIcon icon = MessageIcon.Question, ConfirmButtons buttons = ConfirmButtons.OkCancel)
    {
        // Settings are loaded before any window exists, there is nobody to ask yet
        if (GetOwner() == null)
        {
            Log.Warn(title, message);
            return true;
        }

        (string, bool?)[] choices = buttons == ConfirmButtons.YesNo
            ? [("Yes", true), ("No", false)]
            : [("OK", true), ("Cancel", false)];

        var result = await ShowAsync(message, title, icon, choices).ConfigureAwait(true);
        return result == true;
    }

    /// <summary>
    /// Asks to confirm something with buttons that say what each choice does, like the WinForms task dialogs.
    /// </summary>
    public static async Task<bool> ConfirmAsync(string message, string title, string confirmText, string cancelText, MessageIcon icon = MessageIcon.Question)
    {
        var result = await ShowAsync(message, title, icon, [(confirmText, true), (cancelText, false)]).ConfigureAwait(true);
        return result == true;
    }

    /// <summary>
    /// Asks a yes or no question that can also be cancelled.
    /// </summary>
    /// <returns><see langword="null"/> when cancelled.</returns>
    public static Task<bool?> AskYesNoCancelAsync(string message, string title, MessageIcon icon = MessageIcon.Question)
    {
        return ShowAsync(message, title, icon, [("Yes", true), ("No", false), ("Cancel", null)]);
    }

    /// <summary>
    /// Asks for a line of text, like the WinForms PromptForm.
    /// </summary>
    /// <returns><see langword="null"/> when cancelled.</returns>
    public static async Task<string?> PromptAsync(string title)
    {
        if (GetOwner() is not { } owner)
        {
            return null;
        }

        string? result = null;

        var window = new Window
        {
            Title = title,
            SizeToContent = SizeToContent.Height,
            Width = 380,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };

        var textBox = new TextBox();

        var submitButton = new Button { Content = "Submit", MinWidth = 80, IsDefault = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        submitButton.Click += (_, _) =>
        {
            result = textBox.Text ?? string.Empty;
            window.Close();
        };

        var cancelButton = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancelButton.Click += (_, _) => window.Close();

        window.Content = new StackPanel
        {
            Margin = new(16),
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = string.Concat(title, ":") },
                textBox,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Margin = new(0, 8, 0, 0),
                    Children = { submitButton, cancelButton },
                },
            },
        };

        window.Opened += (_, _) => textBox.Focus();

        await window.ShowDialog(owner).ConfigureAwait(true);

        return result;
    }

    internal static Window? GetOwner()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return null;
        }

        foreach (var window in desktop.Windows)
        {
            if (window.IsActive)
            {
                return window;
            }
        }

        return desktop.MainWindow;
    }

    private static async Task<bool?> ShowAsync(string message, string title, MessageIcon icon, (string Text, bool? Result)[] choices)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(() => ShowAsync(message, title, icon, choices)).ConfigureAwait(false);
        }

        var owner = GetOwner();

        if (owner == null)
        {
            Log.Info(title, message);
            return choices[0].Result;
        }

        bool? result = null;

        var window = new Window
        {
            Title = title,
            SizeToContent = SizeToContent.WidthAndHeight,
            MinWidth = 320,
            MaxWidth = 720,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };

        foreach (var (text, choiceResult) in choices)
        {
            var button = new Button { Content = text, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Click += (_, _) =>
            {
                result = choiceResult;
                window.Close();
            };
            buttons.Children.Add(button);
        }

        var iconName = icon switch
        {
            MessageIcon.Question => "Info",
            _ => "About",
        };

        var body = new DockPanel { Margin = new(16), LastChildFill = true };

        DockPanel.SetDock(buttons, Dock.Bottom);
        buttons.Margin = new(0, 16, 0, 0);
        body.Children.Add(buttons);

        var iconBlock = AppIcons.Create(iconName, 32);
        iconBlock.Margin = new(0, 0, 16, 0);
        iconBlock.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(iconBlock, Dock.Left);
        body.Children.Add(iconBlock);

        body.Children.Add(new SelectableTextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        });

        window.Content = body;

        await window.ShowDialog(owner).ConfigureAwait(true);

        // Closing through the title bar is the same as picking the last (dismissive) choice
        return result ?? choices[^1].Result;
    }
}
