using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using WinForms = System.Windows.Forms;

namespace GUI.Controls;

/// <summary>
/// A GL viewport with a sidebar of viewer options, the Avalonia counterpart of the WinForms RendererControl.
/// </summary>
sealed class RendererControl : Grid
{
    private const double SidebarWidth = 220;

    private readonly StackPanel controlsPanel;
    private readonly Panel controlsHost;
    private readonly ScrollViewer sidebar;
    private readonly GridSplitter splitter;
    private readonly TextBlock moveSpeed;
    private readonly Dictionary<string, StackPanel> namedGroups = [];
    private readonly bool isPreview;
    private readonly Grid toolbar;
    private readonly StackPanel toolbarLeftItems;
    private readonly StackPanel toolbarCenterItems;
    private readonly StackPanel toolbarRightItems;
    private Panel? currentControlsTarget;

    public Panel GLControlContainer { get; }

    public RendererControl(bool isPreview = false)
    {
        this.isPreview = isPreview;

        controlsPanel = new StackPanel { Margin = new(6, 4, 8, 8) };
        controlsPanel.Classes.Add("sidebar");

        sidebar = new ScrollViewer
        {
            Content = controlsPanel,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };

        GLControlContainer = new Panel { ClipToBounds = true, Background = Brushes.Black };

        moveSpeed = new TextBlock
        {
            Text = "Move speed: 1.0x (scroll to change)",
            Margin = new(6, 2),
            Opacity = 0.75,
            FontSize = 11,
        };

        // The move speed sits at the bottom of the options column, like in the WinForms viewer
        DockPanel.SetDock(moveSpeed, Dock.Bottom);
        controlsHost = new DockPanel { Children = { moveSpeed, sidebar } };

        toolbarLeftItems = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Left };
        toolbarCenterItems = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center };
        toolbarRightItems = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right };

        // Above the viewport, only shown once a viewer adds something to it
        toolbar = new Grid
        {
            IsVisible = false,
            Margin = new(2),
            Children = { toolbarLeftItems, toolbarCenterItems, toolbarRightItems },
        };

        DockPanel.SetDock(toolbar, Dock.Top);
        var viewportHost = new DockPanel { Children = { toolbar, GLControlContainer } };

        splitter = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Background = Brushes.Transparent };

        // The full viewer has options on the left, a package preview keeps the list on the left and options on the right
        ColumnDefinitions = isPreview
            ? new ColumnDefinitions($"*,4,{SidebarWidth}")
            : new ColumnDefinitions($"{SidebarWidth},4,*");

        SetColumn(controlsHost, isPreview ? 2 : 0);
        SetColumn(splitter, 1);
        SetColumn(viewportHost, isPreview ? 0 : 2);

        Children.Add(controlsHost);
        Children.Add(splitter);
        Children.Add(viewportHost);
    }

    private Panel ControlsPanel => currentControlsTarget ?? controlsPanel;

    public void AddControl(WinForms.Control control) => ControlsPanel.Children.Add(control.Native);

    public void AddControl(Control control) => ControlsPanel.Children.Add(control);

    /// <summary>
    /// Shows the previewed file's name as the first item in the controls panel. Used in preview mode,
    /// where there is no tab header to display the file name.
    /// </summary>
    public void AddPreviewFileName(string fileName, int imageIndex)
    {
        var header = new TextBlock
        {
            Text = fileName,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new(6, 6, 6, 2),
        };
        ToolTip.SetTip(header, fileName);

        DockPanel.SetDock(header, Dock.Top);
        controlsHost.Children.Insert(0, header);
    }

    public static GLViewerCheckboxControl CreateCheckBox(string name, bool defaultChecked, Action<bool> changeCallback)
    {
        var checkbox = new GLViewerCheckboxControl(name, defaultChecked);
        checkbox.CheckBox.CheckedChanged += (_, __) =>
        {
            changeCallback(checkbox.CheckBox.Checked);
        };

        return checkbox;
    }

    public WinForms.CheckBox AddCheckBox(string name, bool defaultChecked, Action<bool> changeCallback)
    {
        var checkbox = CreateCheckBox(name, defaultChecked, changeCallback);
        AddControl(checkbox);

        return checkbox.CheckBox;
    }

    public WinForms.ComboBox AddSelection(string name, Action<string, int> changeCallback, bool horizontal = false, bool fill = false)
    {
        var selectionControl = new GLViewerSelectionControl(name, horizontal);
        AddControl(selectionControl);

        var comboBox = selectionControl.ComboBox;
        comboBox.SelectedIndexChanged += (_, __) =>
        {
            if (comboBox.SelectedItem is string selectedItem)
            {
                changeCallback(selectedItem, comboBox.SelectedIndex);
            }
            else if (comboBox.SelectedItem is ThemedComboBoxItem selectedThemedItem)
            {
                changeCallback(selectedThemedItem.Text, comboBox.SelectedIndex);
            }
        };

        return comboBox;
    }

    public WinForms.CheckedListBox AddMultiSelection(string name, Action<WinForms.CheckedListBox>? initializeCallback, Action<IEnumerable<string>> changeCallback)
        => AddMultiSelectionControl(name, initializeCallback, changeCallback).CheckedListBox;

    public WinForms.CheckedListBox AddMultiSelection<T>(string name, Action<WinForms.CheckedListBox>? initializeCallback, Action<IEnumerable<T>> changeCallback)
        => AddMultiSelectionControl(name, initializeCallback, changeCallback).CheckedListBox;

    public GLViewerMultiSelectionControl AddMultiSelectionControl(string name, Action<WinForms.CheckedListBox>? initializeCallback, Action<IEnumerable<string>> changeCallback)
        => AddMultiSelectionControl<string>(name, initializeCallback, changeCallback);

    // The list items are of type T, and the callback receives the checked ones as T
    public GLViewerMultiSelectionControl AddMultiSelectionControl<T>(string name, Action<WinForms.CheckedListBox>? initializeCallback, Action<IEnumerable<T>> changeCallback)
    {
        var selectionControl = new GLViewerMultiSelectionControl(name);
        var listBox = selectionControl.CheckedListBox;

        initializeCallback?.Invoke(listBox);

        AddControl(selectionControl);

        listBox.ItemCheck += (_, e) =>
        {
            // Manually calculate the new checked items since ItemCheck is called before CheckedItems is updated
            if (listBox.Items[e.Index] is T changedItem)
            {
                var checkedItems = listBox.CheckedItems.OfType<T>().ToHashSet();

                if (e.NewValue == WinForms.CheckState.Checked)
                {
                    checkedItems.Add(changedItem);
                }
                else if (e.NewValue == WinForms.CheckState.Unchecked)
                {
                    checkedItems.Remove(changedItem);
                }

                changeCallback(checkedItems);
            }
        };

        return selectionControl;
    }

    /// <summary>
    /// Adds a box of checkable items nested by their paths, see <see cref="GLViewerTreeSelectionControl"/>.
    /// </summary>
    /// <param name="name">The title of the box.</param>
    /// <param name="paths">The paths of the items. Each group a path passes through gets an item too.</param>
    /// <param name="changeCallback">Called with the paths of the checked items whenever one changes.</param>
    /// <param name="initiallyChecked">Whether the items start checked.</param>
    /// <param name="foldGroups">Whether the groups start folded away, but for a lone item at the top, which lists them.</param>
    public GLViewerTreeSelectionControl AddTreeSelection(string name, IEnumerable<string> paths, Action<IEnumerable<string>> changeCallback, bool initiallyChecked = true, bool foldGroups = false)
        => AddTreeSelection(name, paths, changeCallback, _ => initiallyChecked, foldGroups);

    /// <summary>
    /// Adds checkable items nested by their paths, each checked as <paramref name="isChecked"/> says. A group that is
    /// not one of the paths is checked while every item below it is.
    /// </summary>
    /// <param name="isChecked">Whether the item of a path starts checked.</param>
    /// <inheritdoc cref="AddTreeSelection(string, IEnumerable{string}, Action{IEnumerable{string}}, bool, bool)"/>
    public GLViewerTreeSelectionControl AddTreeSelection(string name, IEnumerable<string> paths, Action<IEnumerable<string>> changeCallback, Func<string, bool> isChecked, bool foldGroups = false)
    {
        var selectionControl = new GLViewerTreeSelectionControl(name, paths, isChecked, foldGroups);
        selectionControl.CheckedPathsChanged += changeCallback;

        AddControl(selectionControl);

        return selectionControl;
    }

    public GLViewerSliderControl AddTrackBar(string name, Action<float> changeCallback, float defaultValue = 0f)
    {
        var trackBar = new GLViewerSliderControl();
        Avalonia.Automation.AutomationProperties.SetName(trackBar.Slider.Native, name);
        trackBar.Slider.Value = defaultValue;
        trackBar.Slider.ValueChanged = changeCallback;

        AddControl(trackBar);

        return trackBar;
    }

    /// <summary>
    /// Builds a row with the name in the left half and the editor beside it, so stacked rows line up.
    /// Trailing controls sit at the right end of the editor column.
    /// </summary>
    public static Control CreatePropertyRow(string name, Control? editor, params Control[] trailing)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Margin = new(0, 1) };

        var label = new TextBlock
        {
            Text = name,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        ToolTip.SetTip(label, name);
        grid.Children.Add(label);

        var editors = new DockPanel { LastChildFill = true };
        Grid.SetColumn(editors, 1);

        foreach (var control in trailing)
        {
            DockPanel.SetDock(control, Avalonia.Controls.Dock.Right);
            control.Margin = new(4, 0, 0, 0);
            editors.Children.Add(control);
        }

        if (editor != null)
        {
            editors.Children.Add(editor);
        }

        grid.Children.Add(editors);
        return grid;
    }

    /// <summary>
    /// A slider over a range and a number field to go beside it, for a property row. Typing a value outside
    /// the range widens the slider to include it.
    /// </summary>
    public static (Control Slider, Control Field) CreateRangedFloatEditor(float value, float min, float max, bool wholeNumbers, Action<float> changeCallback)
    {
        var slider = new Avalonia.Controls.Slider
        {
            Minimum = Math.Min(min, value),
            Maximum = Math.Max(max, value),
            Value = value,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var field = new NumericUpDown
        {
            Minimum = decimal.MinValue,
            Maximum = decimal.MaxValue,
            Value = (decimal)value,
            Increment = wholeNumbers ? 1m : 0.01m,
            FormatString = wholeNumbers ? "0" : "0.##",
            ShowButtonSpinner = false,
            Width = 56,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var syncing = false;

        slider.ValueChanged += (_, e) =>
        {
            if (syncing)
            {
                return;
            }

            var newValue = (float)e.NewValue;
            newValue = wholeNumbers ? MathF.Round(newValue) : newValue;

            syncing = true;
            field.Value = (decimal)newValue;
            syncing = false;

            changeCallback(newValue);
        };

        field.ValueChanged += (_, e) =>
        {
            if (syncing || e.NewValue is not { } typed)
            {
                return;
            }

            var newValue = (float)typed;

            syncing = true;
            slider.Minimum = Math.Min(slider.Minimum, newValue);
            slider.Maximum = Math.Max(slider.Maximum, newValue);
            slider.Value = newValue;
            syncing = false;

            changeCallback(newValue);
        };

        return (slider, field);
    }

    public static Control CreateFloatInput(string name, Action<float> onValChanged, float startValue = 0, float minValue = 0, float maxValue = 1000)
    {
        var numeric = new NumericUpDown
        {
            Minimum = (decimal)minValue,
            Maximum = (decimal)maxValue,
            Value = (decimal)Math.Clamp(startValue, minValue, maxValue),
            Increment = 0.1m,
            FormatString = "0.###",
            Width = 110,
        };

        numeric.ValueChanged += (_, e) =>
        {
            if (e.NewValue is { } value)
            {
                onValChanged((float)value);
            }
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(numeric, 1);
        grid.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
        grid.Children.Add(numeric);
        return grid;
    }

    public ControlGroup BeginGroup(string title)
    {
        if (!namedGroups.TryGetValue(title, out var content))
        {
            content = new StackPanel();
            content.Classes.Add("sidebar");

            var header = new TextBlock { Text = title };
            header.Classes.Add("groupHeader");

            controlsPanel.Children.Add(new StackPanel
            {
                Classes = { "sidebar" },
                Children =
                {
                    header,
                    new Border
                    {
                        BorderThickness = new(1, 0, 0, 0),
                        BorderBrush = new SolidColorBrush(Colors.Gray, 0.5),
                        Padding = new(6, 0, 0, 0),
                        Child = content,
                    },
                },
            });

            namedGroups[title] = content;
        }

        currentControlsTarget = content;
        return new ControlGroup(this);
    }

    public ref struct ControlGroup(RendererControl? owner)
    {
        public void Dispose()
        {
            owner?.currentControlsTarget = null;
            owner = null;
        }
    }

    public void AddDivider()
    {
        ControlsPanel.Children.Add(new Border
        {
            Height = 1,
            Margin = new(0, 8),
            Background = new SolidColorBrush(Colors.Gray, 0.5),
        });
    }

    /// <summary>Adds a button to the toolbar above the viewport, either on its left or in its middle.</summary>
    public ThemedButton AddToolbarButton(string text, Action onClick, bool centered = false)
    {
        var button = new ThemedButton(text, onClick);
        AddToolbarItem(button.Native, centered ? toolbarCenterItems : toolbarLeftItems);

        return button;
    }

    /// <summary>Adds a button that stays pressed while on to the toolbar above the viewport.</summary>
    public ThemedToggleButton AddToolbarToggle(string text, bool initialChecked, Action<bool> onToggled, bool centered = false)
    {
        var button = new ThemedToggleButton(text) { Checked = initialChecked };
        AddToolbarItem(button.Native, centered ? toolbarCenterItems : toolbarLeftItems);
        button.Toggled += onToggled;

        return button;
    }

    /// <summary>Adds a dropdown on the right of the toolbar above the viewport.</summary>
    /// <param name="changeCallback">Called with the selected item's text and index.</param>
    /// <param name="defaultItemText">Shown while nothing is picked.</param>
    public WinForms.ComboBox AddToolbarSelection(Action<string, int> changeCallback, string? defaultItemText = null)
    {
        var comboBox = new WinForms.ComboBox();

        if (comboBox.Native is ComboBox native)
        {
            native.MinWidth = 180;
            native.PlaceholderText = defaultItemText;
        }

        comboBox.SelectedIndexChanged += (_, _) =>
        {
            if (comboBox.SelectedItem is string selectedItem)
            {
                changeCallback(selectedItem, comboBox.SelectedIndex);
            }
            else if (comboBox.SelectedItem is ThemedComboBoxItem selectedThemedItem)
            {
                changeCallback(selectedThemedItem.Text, comboBox.SelectedIndex);
            }
        };

        AddToolbarItem(comboBox.Native, toolbarRightItems);

        return comboBox;
    }

    private void AddToolbarItem(Control item, StackPanel side)
    {
        side.Children.Add(item);
        toolbar.IsVisible = true;
    }

    public void SetMoveSpeed(string text) => moveSpeed.Text = text;

    public void UseWideSplitter()
    {
        // Do not change the splitter distance if the controls got swapped for preview
        if (isPreview)
        {
            return;
        }

        ColumnDefinitions[0].Width = new GridLength(450);
    }

    public void HideSidebar()
    {
        controlsHost.IsVisible = false;
        splitter.IsVisible = false;
        ColumnDefinitions[isPreview ? 2 : 0].Width = new GridLength(0);
    }

    /// <summary>Avalonia layout is already in device independent units, so this is the identity.</summary>
#pragma warning disable CA1822 // Shared code calls it on the instance like the WinForms extension
    public int AdjustForDPI(float value) => (int)value;
#pragma warning restore CA1822
}
