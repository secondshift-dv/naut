using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Automation;
using Neuterradise.App.Activity;
using Neuterradise.App.Design.Themes;
using Neuterradise.App.Maintenance;
using Neuterradise.App.Localization;
using Neuterradise.App.Presentation;
using Neuterradise.App.Settings;
using Neuterradise.App.Shell;
using Neuterradise.App.SystemServices.Storage;
using Neuterradise.App.Trash;

namespace Neuterradise.App.Ui;

/// <summary>
/// Settings: the quietest surface. Visible prose is resolved at the presentation boundary so a warm
/// language switch never exposes renderer-neutral diagnostic strings from the backing view models.
/// </summary>
public sealed class SettingsSurface : Surface
{
    private const double RailBreakpoint = 860;
    private readonly SettingsViewModel _vm;
    private readonly Grid _root = UI.Grid("auto,*", "168,*");
    private readonly StackPanel _rail = UI.V(1);
    private readonly ScrollViewer _content;
    private readonly StackPanel _page = UI.V(12);
    private Disposables _sectionBag = new();
    private bool _hasRendered;
    private SettingsSection _renderedSection;
    private SettingsSubsection? _renderedSubsection;
    private string _appearanceGroup = "presets";
    private string _appearanceStyle = PresentationSlots.Theme;
    private bool _appearancePackOverrides;
    private UIElement? _appearanceContent;
    private string? _customizePackId;
    private string _presentationTab = PresentationManagementView.DefaultTab;

    public SettingsSurface(AppServices services, SettingsViewModel vm) : base(services)
    {
        _vm = vm;
        _root.Background = ThemeRuntime.Current.Brush("canvas");

        var railScroll = UI.Scroll(_rail.Margin(6, 8, 6, 8));
        railScroll.Padding = new Thickness(0);
        var railSurface = new Border
        {
            Child = railScroll,
            Background = ThemeRuntime.Current.Brush("surface1"),
            BorderBrush = ThemeRuntime.Current.Brush("borderSubtle"),
            BorderThickness = new Thickness(0, 0, 1, 0)
        };
        _root.Children.Add(railSurface.At(0, 0, rowSpan: 2));
        _page.MaxWidth = 880;
        _page.HorizontalAlignment = HorizontalAlignment.Left;
        _content = UI.Scroll(_page.Margin(16, 12, 16, 20));
        _content.SizeChanged += (_, _) => UpdateContentEnvelope();
        _root.Children.Add(_content.At(0, 1, rowSpan: 2));
        _root.SizeChanged += (_, _) =>
        {
            var narrow = _root.ActualWidth < RailBreakpoint;
            _root.ColumnDefinitions[0].Width = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(_root.ActualWidth < 1150 ? 176 : 200);
            railSurface.BorderThickness = narrow ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 1, 0);
            _root.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            railSurface.At(0, 0, rowSpan: narrow ? 1 : 2, columnSpan: narrow ? 2 : 1);
            _content.At(narrow ? 1 : 0, narrow ? 0 : 1, rowSpan: narrow ? 1 : 2, columnSpan: narrow ? 2 : 1);
            _rail.Orientation = narrow ? Orientation.Horizontal : Orientation.Vertical;
            ScrollInteraction.ConfigureAxis(railScroll, narrow);
            foreach (var entry in _rail.Children.OfType<FrameworkElement>())
            {
                if (entry is Border) entry.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
                else entry.MaxWidth = narrow ? 180 : double.PositiveInfinity;
            }
        };

        Bag.Add(Observe.Props(_vm, Render,
            nameof(SettingsViewModel.ActiveSection),
            nameof(SettingsViewModel.ActiveSubsection),
            nameof(SettingsViewModel.CurrentLanguage),
            nameof(SettingsViewModel.ManagedStorageFormatted),
            nameof(SettingsViewModel.HasStorageMetrics),
            nameof(SettingsViewModel.StorageMetricsStatus),
            nameof(SettingsViewModel.TotalProfilesCount),
            nameof(SettingsViewModel.ActiveMediaCount),
            nameof(SettingsViewModel.UnresolvedFaceCount),
            nameof(SettingsViewModel.UpdateFeedUrl),
            nameof(SettingsViewModel.PublishedRelease),
            nameof(SettingsViewModel.ThirdPartyComponents),
            nameof(SettingsViewModel.Status),
            nameof(SettingsViewModel.ErrorMessage)));
        ThemeRuntime.Current.Changed += OnThemeChanged;
        Bag.Add(() => ThemeRuntime.Current.Changed -= OnThemeChanged);
        Render();
    }

    private void UpdateContentEnvelope()
    {
        var viewportWidth = _content.ViewportWidth > 0
            ? _content.ViewportWidth
            : _content.ActualWidth;
        if (viewportWidth <= 0)
        {
            return;
        }

        var available = Math.Max(
            0,
            viewportWidth
            - _content.Padding.Left
            - _content.Padding.Right
            - _page.Margin.Left
            - _page.Margin.Right);
        _page.Width = Math.Min(_page.MaxWidth, available);
    }

    public override FrameworkElement View => _root;

    private void OnThemeChanged() => UiDispatch.Run(Render);

    public override ScreenStateViewModel Model => _vm;

    public override void OnPresentationChanged(PresentationChangedEventArgs args)
    {
        if (args.PacksChanged || args.Slots.Any(slot => slot.StartsWith("appearance.", StringComparison.Ordinal)))
        {
            Render();
        }
    }

    protected override void OnActivated(AppRoute route)
    {
        var target = route switch
        {
            TrashRoute => new SettingsRoute(SettingsSection.Trash),
            VaultHealthRoute => new SettingsRoute(SettingsSection.Vault, SettingsSubsection.VaultHealth),
            SettingsRoute settings => settings,
            _ => new SettingsRoute(),
        };
        var refreshOpenPresentation = target.Section == SettingsSection.Presentation
            && _vm.ActiveSection == target.Section && _vm.ActiveSubsection == target.Subsection
            && _presentationTab != PresentationManagementView.DefaultTab;
        if (target.Section == SettingsSection.Presentation)
            _presentationTab = PresentationManagementView.DefaultTab;
        if (target.Section == SettingsSection.Appearance) _appearanceGroup = "presets";
        var refreshAppearance = target.Section == SettingsSection.Appearance && _vm.ActiveSection == target.Section;
        _vm.ApplyRoute(target);
        if (refreshOpenPresentation) Render();
        else if (refreshAppearance) RenderAppearance();
    }

    private void RenderRail()
    {
        _rail.Children.Clear();
        var theme = ThemeRuntime.Current;
        var order = new[]
        {
            SettingsSection.Appearance, SettingsSection.Language, SettingsSection.Presentation,
            SettingsSection.Vault, SettingsSection.PeopleOrganization, SettingsSection.Activity, SettingsSection.Trash,
            SettingsSection.About,
        };
        foreach (var key in order)
        {
            var item = _vm.RailItems.First(item => item.Key == key);
            if (key is SettingsSection.Vault or SettingsSection.About)
            {
                var divider = UI.Divider();
                divider.Margin = new Thickness(8, 8, 8, 8);
                divider.Visibility = _root.ActualWidth < RailBreakpoint ? Visibility.Collapsed : Visibility.Visible;
                _rail.Children.Add(divider);
            }
            var selected = item.Key == _vm.ActiveSection;
            var entry = new Button
            {
                Content = UI.Text(item.Title, "control", maxLines: 2),
                Padding = new Thickness(10, 6, 10, 6),
                CornerRadius = new CornerRadius(8),
                Background = selected ? theme.Brush("surfaceSelected") : theme.Brush("transparent"),
                BorderBrush = theme.Brush("transparent"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Tag = item.Key,
                MaxWidth = _root.ActualWidth < RailBreakpoint ? 180 : double.PositiveInfinity,
            };
            entry.Tip(item.Description);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(entry, item.Title);
            entry.Click += (_, _) => Services.Navigation.Navigate(new SettingsRoute(item.Key));
            _rail.Children.Add(entry);
        }
    }

    private void Render()
    {
        var preserveScroll = _hasRendered
            && _renderedSection == _vm.ActiveSection
            && _renderedSubsection == _vm.ActiveSubsection;
        var previousOffset = _content.VerticalOffset;

        RenderRail();
        _root.Background = ThemeRuntime.Current.Brush("canvas");
        _sectionBag.Dispose();
        _sectionBag = new Disposables();
        _page.Children.Clear();

        var title = _vm.RailItems.FirstOrDefault(r => r.Key == _vm.ActiveSection)?.Title
            ?? UI.T("Nav.Settings", "Settings");
        _page.Children.Add(UI.Text(title, "page-title"));

        if (_vm.HasError && !string.IsNullOrWhiteSpace(_vm.ErrorMessage))
        {
            _page.Children.Add(UI.Surface(
                UI.WrappedText(_vm.ErrorMessage, "body", "danger"),
                Material.Deep,
                10,
                12));
        }

        UIElement section = (_vm.ActiveSection, _vm.ActiveSubsection) switch
        {
            (SettingsSection.Appearance, _) => Appearance(),
            (SettingsSection.Presentation, _) => new PresentationManagementView(
                Services,
                _presentationTab,
                tab => _presentationTab = tab).View,
            (SettingsSection.Vault, SettingsSubsection.VaultHealth) => Health(_vm.Health),
            (SettingsSection.Vault, _) => Vault(),
            (SettingsSection.PeopleOrganization, SettingsSubsection.Categories) => OrganizationCategories(),
            (SettingsSection.PeopleOrganization, SettingsSubsection.Tags) => OrganizationTags(),
            (SettingsSection.PeopleOrganization, _) => PeopleOrganization(),
            (SettingsSection.Activity, _) => Activity(_vm.Activity),
            (SettingsSection.Language, _) => Language(),
            (SettingsSection.Trash, _) => Trash(_vm.Trash),
            (SettingsSection.About, _) => About(),
            _ => Appearance(),
        };
        _page.Children.Add(section);
        _appearanceContent = _vm.ActiveSection == SettingsSection.Appearance ? section : null;

        var targetOffset = preserveScroll ? previousOffset : 0;
        _content.ChangeView(null, targetOffset, null, true);
        _content.DispatcherQueue.TryEnqueue(() =>
        {
            if (_page.Children.Contains(section)) _content.ChangeView(null, targetOffset, null, true);
        });
        _renderedSection = _vm.ActiveSection;
        _renderedSubsection = _vm.ActiveSubsection;
        _hasRendered = true;
    }

    private static T AppearanceControl<T>(T control, string id) where T : FrameworkElement
    {
        AutomationProperties.SetAutomationId(control, "appearance." + id);
        if (control is Button { Content: TextBlock text })
        {
            text.TextWrapping = TextWrapping.Wrap;
            text.MaxLines = 2;
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            control.Tip(text.Text);
        }
        return control;
    }

    private void RenderAppearance(bool resetScroll = false)
    {
        if (_vm.ActiveSection != SettingsSection.Appearance || _appearanceContent is not { } previous
            || !_page.Children.Contains(previous)) return;
        string? focusId = null;
        if (_root.XamlRoot is { } xamlRoot && FocusManager.GetFocusedElement(xamlRoot) is Control { FocusState: FocusState.Keyboard } focused)
        {
            for (DependencyObject? node = focused; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is FrameworkElement element && AutomationProperties.GetAutomationId(element) is { Length: > 0 } id
                    && id.StartsWith("appearance.", StringComparison.Ordinal)) focusId ??= id;
                if (ReferenceEquals(node, previous)) break;
                if (ReferenceEquals(node, _root)) { focusId = null; break; }
            }
        }
        var offset = resetScroll ? 0 : _content.VerticalOffset;
        var section = Appearance();
        var index = _page.Children.IndexOf(previous);
        _page.Children.RemoveAt(index);
        _page.Children.Insert(index, section);
        _appearanceContent = section;
        _content.ChangeView(null, offset, null, true);
        _content.DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsActive || !ReferenceEquals(_appearanceContent, section)) return;
            _content.ChangeView(null, offset, null, true);
            if (focusId is not null) RestoreAppearanceFocus(section, focusId);
        });
    }

    private static bool RestoreAppearanceFocus(DependencyObject node, string id)
    {
        if (node is Control { IsEnabled: true } control && AutomationProperties.GetAutomationId(control) == id)
            return control.Focus(FocusState.Keyboard);
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
            if (RestoreAppearanceFocus(VisualTreeHelper.GetChild(node, index), id)) return true;
        return false;
    }

    private UIElement Appearance()
    {
        var tabs = UI.Wrap(6);
        foreach (var (id, key, fallback) in new[]
        {
            ("presets", "Settings.Appearance.Presets", "Presets"),
            ("style", "Settings.Appearance.VisualStyle", "Visual style"),
            ("navigation", "Settings.Appearance.Navigation", "Navigation"),
            ("buttons", "Settings.Appearance.Buttons", "Buttons"),
        })
        {
            var group = id;
            tabs.Children.Add(AppearanceControl(UI.Tab(UI.T(key, fallback), _appearanceGroup == group, () =>
            {
                if (_appearanceGroup == group) return;
                _appearanceGroup = group;
                RenderAppearance(resetScroll: true);
            }), "group." + group));
        }

        UIElement section = _appearanceGroup switch
        {
            "presets" => UI.V(18, GlobalPresets(), UI.Divider(),
                UI.Section(UI.T("Interaction.Workspace", "Workspace presets"), null, WorkspaceSettings())),
            "navigation" => UI.V(18, NavigationSettings(), UI.Divider(),
                UI.Section(UI.T("Interaction.Settings", "Interaction"), null, InteractionSettings())),
            "buttons" => AppearanceButtons(),
            _ => AppearanceStyle(),
        };
        return UI.V(12, tabs, UI.Divider(), section);
    }

    private FrameworkElement AppearanceStyle()
    {
        var tabs = UI.Wrap(6);
        foreach (var (slot, key, fallback) in new[]
        {
            (PresentationSlots.Theme, "Settings.Appearance.Theme", "Theme"),
            (PresentationSlots.Typography, "Settings.Presentation.Fonts", "Font"),
            (PresentationSlots.ControlSkin, "Settings.Presentation.ControlStyles", "Control Styles"),
        })
        {
            var selectedSlot = slot;
            tabs.Children.Add(AppearanceControl(UI.Chip(UI.T(key, fallback), _appearanceStyle == selectedSlot, () =>
            {
                if (_appearanceStyle == selectedSlot) return;
                _appearanceStyle = selectedSlot;
                RenderAppearance(resetScroll: true);
            }), "style." + selectedSlot));
        }
        return UI.V(12, tabs, AppearanceDefinitionSection(_appearanceStyle));
    }

    private FrameworkElement AppearanceButtons()
    {
        var tabs = UI.Wrap(6);
        void Add(bool pack, string key, string fallback) => tabs.Children.Add(AppearanceControl(UI.Tab(UI.T(key, fallback), _appearancePackOverrides == pack, () =>
        {
            if (_appearancePackOverrides == pack) return;
            _appearancePackOverrides = pack;
            RenderAppearance(resetScroll: true);
        }), "buttons." + key));
        Add(false, "Settings.Appearance.ButtonsGeneral", "General");
        Add(true, "Settings.Appearance.PackOverrides", "Pack overrides");
        return UI.V(12, tabs, _appearancePackOverrides
            ? UI.Section(UI.T("Settings.Appearance.CustomizeButtons", "Customize buttons"), null, CustomizeButtonSettings(packOnly: true))
            : UI.V(18, UI.Section(UI.T("Customize.Figure.Title", "3D Figure"), null, FigureButtonSettings()), UI.Divider(),
                UI.Section(UI.T("Settings.Appearance.CustomizeButtons", "Customize buttons"), null, CustomizeButtonSettings(packOnly: false))));
    }

    private void SubmitAppearancePreferences(Func<ShellNavigationConfiguration, ShellNavigationConfiguration> change) =>
        Services.RunUserAction(Services.Root!.UpdateShellNavigationAsync(change), "SettingsSurface.AppearancePreferences",
            UI.T("Customize.ApplyFailed", "Could not apply. Nothing was changed."));

    private FrameworkElement WorkspaceSettings()
    {
        var root = Services.Root!;
        var current = root.ShellNavigation;
        var panel = UI.V(10, UI.WrappedText(UI.T("Interaction.WorkspaceHelp", "Workspace presets change navigation, page size and controls without changing presentation packs. 3D Figure button preferences are independent."), "body"));
        var presets = new (string Name, WorkspaceAppearance Value)[]
        {
            (UI.T("Interaction.WorkspaceDefault", "Default"), new()),
            (UI.T("Interaction.WorkspaceCollector", "Collector"), new(PageSize: 96)),
            (UI.T("Interaction.WorkspaceCinematic", "Cinematic"), new(Navigator: ShellVisibility.Hidden, Breadcrumb: ShellVisibility.Hidden, HideSwitch: true, ShowCustomize: false)),
            (UI.T("Interaction.WorkspaceMinimal", "Minimalist"), new(Native: true, Breadcrumb: ShellVisibility.Hidden, ShowCustomize: false, Animate: false, PageSize: 24)),
        };
        var active = WorkspaceAppearance.Capture(current);
        var choices = UI.Wrap(6);
        foreach (var (name, value) in presets)
            choices.Children.Add(AppearanceControl(UI.Tab(name, active == value, () => SubmitAppearancePreferences(value.Apply)), "workspace." + name));
        if (current.CustomWorkspace is { } custom)
            choices.Children.Add(AppearanceControl(UI.Tab(UI.T("Interaction.WorkspaceCustom", "Custom"), active == custom, () => SubmitAppearancePreferences(custom.Apply)), "workspace.custom"));
        panel.Children.Add(choices);
        panel.Children.Add(AppearanceControl(UI.Button(UI.T("Interaction.SaveWorkspace", "Save current as Custom"),
            () => SubmitAppearancePreferences(latest => latest with { CustomWorkspace = WorkspaceAppearance.Capture(latest) })), "workspace.save"));
        var sizes = new ComboBox { Header = UI.T("Interaction.WorkspacePageSize", "Gallery page size"), ItemsSource = Neuterradise.App.Gallery.GalleryPageSizes.Allowed, SelectedItem = current.WorkspaceGalleryPageSize };
        sizes.SelectionChanged += (_, _) =>
        {
            if (sizes.SelectedItem is int size) SubmitAppearancePreferences(latest => latest with { WorkspaceGalleryPageSize = size });
        };
        panel.Children.Add(AppearanceControl(sizes, "workspace.page-size"));
        return panel;
    }

    private FrameworkElement InteractionSettings()
    {
        var root = Services.Root!;
        var current = root.ShellNavigation;
        var panel = UI.V(10);
        var animation = new ToggleSwitch { Header = UI.T("Interaction.Animation", "Navigation animation"), IsOn = current.AnimateNavigation };
        animation.Toggled += (_, _) =>
        {
            var enabled = animation.IsOn;
            SubmitAppearancePreferences(latest => latest with { AnimateNavigation = enabled });
        };
        panel.Children.Add(AppearanceControl(animation, "interaction.animation"));
        void Shortcut(string label, string value, Func<InteractionShortcuts, string, InteractionShortcuts> change)
        {
            var combo = new ComboBox { Header = label, ItemsSource = InteractionShortcuts.Choices.Where(key => key == value || change(current.Shortcuts, key).Normalize() == change(current.Shortcuts, key)).Select(key => "Ctrl+" + key).ToArray() };
            combo.SelectedItem = "Ctrl+" + value;
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedItem is string selected && selected.Length == 6)
                    SubmitAppearancePreferences(latest =>
                    {
                        var next = change(latest.Shortcuts, selected[^1].ToString());
                        if (next.Normalize() != next) throw new InvalidOperationException("Shortcut is no longer available.");
                        return latest with { Shortcuts = next };
                    });
            };
            panel.Children.Add(AppearanceControl(combo, "shortcut." + label));
        }
        Shortcut(UI.T("Interaction.Palette", "Command palette"), current.Shortcuts.Palette, (shortcuts, key) => shortcuts with { Palette = key });
        Shortcut(UI.T("Interaction.History", "Profile history"), current.Shortcuts.History, (shortcuts, key) => shortcuts with { History = key });
        Shortcut(UI.T("Interaction.Focus", "Focus mode"), current.Shortcuts.Focus, (shortcuts, key) => shortcuts with { Focus = key });
        panel.Children.Add(AppearanceControl(UI.Button(UI.T("Settings.Interaction.Reset", "Reset shortcuts and animation"), () => SubmitAppearancePreferences(latest => latest with { Shortcuts = new(), AnimateNavigation = true })), "interaction.reset"));
        return panel;
    }

    private FrameworkElement FigureButtonSettings()
    {
        var root = Services.Root!;
        var panel = UI.V(12);
        var current = root.ShellNavigation;
        void Add(string label, bool value, Func<ShellNavigationConfiguration, bool, ShellNavigationConfiguration> change)
        {
            var toggle = new ToggleSwitch { Header = label, IsOn = value,
                OnContent = UI.T("Settings.FigureButtons.FollowPack", "Pack default"), OffContent = UI.T("Settings.Navigation.Hidden", "Hidden") };
            toggle.Toggled += (_, _) =>
            {
                var selected = toggle.IsOn;
                SubmitAppearancePreferences(latest => change(latest, selected));
            };
            panel.Children.Add(AppearanceControl(toggle, "toggle." + label));
        }
        Add(UI.T("Figure.Controls", "Controls"), current.ShowFigureControls, (latest, value) => latest with { ShowFigureControls = value });
        Add(UI.T("Figure.ResetView", "Reset view"), current.ShowFigureReset, (latest, value) => latest with { ShowFigureReset = value });
        panel.Children.Add(UI.WrappedText(UI.T("Settings.FigureButtons.Help", "Pack default respects the pack. Hidden removes the button on every Profile. When space is limited, buttons move to the context menu. Right-click for hidden actions; double-click resets the view."), "caption"));
        return panel;
    }

    private FrameworkElement CustomizeButtonSettings(bool packOnly)
    {
        var root = Services.Root!;
        var panel = UI.V(12);
        var current = root.ShellNavigation;
        void Add(string label, bool value, bool enabled, Func<ShellNavigationConfiguration, bool, ShellNavigationConfiguration> change)
        {
            var toggle = new ToggleSwitch { Header = label, IsOn = value, IsEnabled = enabled };
            toggle.Toggled += (_, _) =>
            {
                var selected = toggle.IsOn;
                SubmitAppearancePreferences(latest => change(latest, selected));
            };
            panel.Children.Add(AppearanceControl(toggle, "toggle." + label));
        }
        if (!packOnly)
        {
            Add(UI.T("Settings.CustomizeButtons.Show", "Show Customize buttons"), current.ShowCustomizeButtons, true,
                (latest, value) => latest with { ShowCustomizeButtons = value });
            Add(UI.T("Nav.Home", "Home"), current.ShowHomeCustomize, current.ShowCustomizeButtons,
                (latest, value) => latest with { ShowHomeCustomize = value });
            Add(UI.T("Nav.Gallery", "Gallery"), current.ShowGalleryCustomize, current.ShowCustomizeButtons,
                (latest, value) => latest with { ShowGalleryCustomize = value });
            Add(UI.T("Card.Customize", "Customize Card"), current.ShowCardCustomize, current.ShowCustomizeButtons,
                (latest, value) => latest with { ShowCardCustomize = value });
            Add(UI.T("Profile.Customize", "Customize Profile"), current.ShowProfileCustomize, current.ShowCustomizeButtons,
                (latest, value) => latest with { ShowProfileCustomize = value });
            panel.Children.Add(UI.WrappedText(UI.T("Settings.CustomizeButtons.Help", "Right-click a surface or card to customize it even when buttons are hidden."), "caption"));
            return panel;
        }
        var packs = Services.Presentation.Packs.Where(pack => pack.IsUsable).ToArray();
        panel.Children.Add(UI.WrappedText(UI.T("Settings.CustomizeButtons.PackHelp", "Pack preferences follow the active surface layout. Gallery Card follows Gallery layout. Default inherits the global surface setting."), "caption"));
        if (packs.Length == 0) return panel;
        var picker = new ComboBox { Header = UI.T("Settings.Presentation.Packs", "Packs"),
            ItemsSource = packs.Select(pack => pack.Manifest.Name + " (" + pack.PackId + ")").ToArray(), IsEnabled = current.ShowCustomizeButtons };
        picker.SelectedIndex = Math.Max(0, Array.FindIndex(packs, pack => pack.PackId == _customizePackId));
        panel.Children.Add(AppearanceControl(picker, "pack.picker"));
        var overrides = UI.V(6);
        panel.Children.Add(overrides);
        void RenderPack()
        {
            overrides.Children.Clear();
            if (picker.SelectedIndex < 0) return;
            var id = packs[picker.SelectedIndex].PackId;
            _customizePackId = id;
            var preference = current.PackCustomize?.GetValueOrDefault(id) ?? new PackCustomizeVisibility();
            void Choice(string label, bool? value, Func<PackCustomizeVisibility, bool?, PackCustomizeVisibility> change)
            {
                var combo = new ComboBox { Header = label, IsEnabled = current.ShowCustomizeButtons,
                    ItemsSource = new[] { UI.T("Interaction.WorkspaceDefault", "Default"), UI.T("Settings.Navigation.Visible", "Visible"), UI.T("Settings.Navigation.Hidden", "Hidden") },
                    SelectedIndex = value is null ? 0 : value.Value ? 1 : 2 };
                combo.SelectionChanged += (_, _) =>
                {
                    if (combo.SelectedIndex < 0) return;
                    bool? next = combo.SelectedIndex == 0 ? null : combo.SelectedIndex == 1;
                    SubmitAppearancePreferences(latest => latest.WithPackCustomize(id, change(latest.PackCustomize?.GetValueOrDefault(id) ?? new PackCustomizeVisibility(), next)));
                };
                overrides.Children.Add(AppearanceControl(combo, "pack." + label));
            }
            Choice(UI.T("Nav.Home", "Home"), preference.Home, (pref, value) => pref with { Home = value });
            Choice(UI.T("Nav.Gallery", "Gallery"), preference.Gallery, (pref, value) => pref with { Gallery = value });
            Choice(UI.T("Card.Customize", "Customize Card"), preference.Card, (pref, value) => pref with { Card = value });
            Choice(UI.T("Profile.Customize", "Customize Profile"), preference.Profile, (pref, value) => pref with { Profile = value });
        }
        picker.SelectionChanged += (_, _) => RenderPack();
        RenderPack();
        return panel;
    }

    internal void RefreshShellNavigation()
    {
        if (IsActive && _vm.ActiveSection == SettingsSection.Appearance) RenderAppearance();
    }

    private FrameworkElement NavigationSettings()
    {
        var root = Services.Root!;
        var current = root.ShellNavigation;
        var panel = UI.V(12);
        FrameworkElement Choice(string title, IEnumerable<(string Label, bool Selected, Func<ShellNavigationConfiguration, ShellNavigationConfiguration> Change)> options)
        {
            var row = UI.Wrap(6);
            foreach (var option in options)
                row.Children.Add(AppearanceControl(UI.Tab(option.Label, option.Selected, () => SubmitAppearancePreferences(option.Change)), "navigation." + title + "." + option.Label));
            return UI.V(4, UI.Text(title, "control"), row);
        }
        panel.Children.Add(Choice(UI.T("Settings.Navigation.Mode", "Navigator mode"), new[]
        {
            (UI.T("Nav.Recovery", "Native navigation"), current.Native, (Func<ShellNavigationConfiguration, ShellNavigationConfiguration>)(latest => latest with { Native = true })),
            (UI.T("Nav.CustomNavigation", "Custom navigation"), !current.Native, (Func<ShellNavigationConfiguration, ShellNavigationConfiguration>)(latest => latest with { Native = false })),
        }));
        string Label(ShellVisibility value) => value switch
        {
            ShellVisibility.AutoHide => UI.T("Settings.Navigation.AutoHide", "Auto-hide"),
            ShellVisibility.Hidden => UI.T("Settings.Navigation.Hidden", "Hidden"),
            _ => UI.T("Settings.Navigation.Visible", "Visible"),
        };
        panel.Children.Add(Choice(UI.T("Settings.Navigation.Navigator", "Navigator visibility"),
            Enum.GetValues<ShellVisibility>().Select(value => (Label(value), current.Navigator == value, (Func<ShellNavigationConfiguration, ShellNavigationConfiguration>)(latest => latest with { Navigator = value })))));
        panel.Children.Add(Choice(UI.T("Settings.Navigation.Breadcrumb", "Breadcrumb visibility"),
            Enum.GetValues<ShellVisibility>().Select(value => (Label(value), current.Breadcrumb == value, (Func<ShellNavigationConfiguration, ShellNavigationConfiguration>)(latest => latest with { Breadcrumb = value })))));
        panel.Children.Add(Choice(UI.T("Settings.Navigation.Switch", "Navigator switch visibility"), new[]
        {
            (Label(ShellVisibility.Visible), !current.HideSwitch, (Func<ShellNavigationConfiguration, ShellNavigationConfiguration>)(latest => latest with { HideSwitch = false })),
            (Label(ShellVisibility.Hidden), current.HideSwitch, (Func<ShellNavigationConfiguration, ShellNavigationConfiguration>)(latest => latest with { HideSwitch = true })),
        }));
        panel.Children.Add(UI.WrappedText(UI.T("Settings.Navigation.Recovery", "Move the pointer to the dock edge for Auto-hide. F10 reveals hidden navigation; Escape toggles temporary visibility. Ctrl + , opens Settings. Settings and Import always keep navigation visible; F10 restores native navigation when custom navigation is active."), "caption"));
        return panel;
    }

    private FrameworkElement GlobalPresets()
    {
        var session = Services.Presentation.BeginPreview(PresentationContext.Global);
        var packs = session.CompatibleGlobalPresets();
        var slots = PresentationSlots.All.Where(slot => slot.Kind is not null && (slot.AllowsScope(ScopeKind.Global) || slot.AllowsScope(ScopeKind.Surface))).Select(slot => slot.Id).ToArray();
        var baseline = slots.Select(slot => session.Resolve(slot).Definition).ToArray();
        session.Cancel();
        var choices = UI.Wrap(8);
        foreach (var pack in packs)
        foreach (var (tag, name) in PreviewSession.GlobalPresetChoices(pack))
        {
            var id = pack.PackId;
            var preview = Services.Presentation.BeginPreview(PresentationContext.Global);
            var selected = preview.TrySelectGlobalPreset(id, tag) && slots.Select(slot => preview.Resolve(slot).Definition).SequenceEqual(baseline);
            preview.Cancel();
            choices.Children.Add(AppearanceControl(UI.Tab(name, selected, () => Services.RunUserAction(ApplyGlobalPresetAsync(id, name, presetTag: tag),
                "SettingsSurface.ApplyGlobalPreset", UI.T("Customize.ApplyFailed", "Could not apply. Nothing was changed."))), "preset." + id + (tag is null ? "" : "." + tag[7..])));
        }
        foreach (var theme in Services.Presentation.DefinitionsOf(DefinitionKinds.Theme))
        foreach (var tag in theme.Tags.Where(t => t.StartsWith("palette:", StringComparison.Ordinal)).Distinct())
        {
            var preview = Services.Presentation.BeginPreview(PresentationContext.Global);
            var usable = preview.TrySelectPalette(theme.Ref.PackId, tag);
            var selected = usable && slots.Select(slot => preview.Resolve(slot).Definition).SequenceEqual(baseline);
            preview.Cancel();
            if (!usable) continue;
            var label = theme.Name + " + " + UI.T("Insights.Charts", "Charts") + " + " + UI.T("Insights.Backdrop", "Backdrop");
            choices.Children.Add(UI.Tab(label, selected, () => Services.RunUserAction(
                ApplyGlobalPresetAsync(theme.Ref.PackId, label, tag), "SettingsSurface.ApplyPalette",
                UI.T("Customize.ApplyFailed", "Could not apply. Nothing was changed."))));
        }
        return UI.Section(UI.T("Settings.Appearance.GlobalPreset", "Global Presets"),
            UI.T("Settings.Appearance.GlobalPreset.Desc", "Apply coordinated global appearance defaults while preserving individual Profile overrides and media."), choices);
    }

    private async Task ApplyGlobalPresetAsync(string packId, string name, string? palette = null, string? presetTag = null)
    {
        var session = Services.Presentation.BeginPreview(PresentationContext.Global);
        if (!(palette is null ? session.TrySelectGlobalPreset(packId, presetTag) : session.TrySelectPalette(packId, palette))) { session.Cancel(); return; }
        if (!await Services.ConfirmAsync(UI.T("Settings.Appearance.GlobalPreset", "Global Presets"),
            palette is not null ? name : UI.F("Settings.Appearance.GlobalPreset.Confirm", "Apply {0} to global appearance, Home, Gallery and Profile defaults?", name),
            UI.T("Common.Save", "Save")).ConfigureAwait(true))
        {
            session.Cancel();
            return;
        }
        var result = await session.ApplyAsync().ConfigureAwait(true);
        if (!result.Succeeded) throw new InvalidOperationException(result.Message);
        Services.Toast(UI.T("Customize.Applied", "Customization applied"), "success");
    }

    private FrameworkElement AppearanceDefinitionSection(string slot)
    {
        var descriptor = PresentationSlots.Get(slot);
        var selected = Services.Presentation.Resolve(slot, PresentationContext.Global).Definition;
        var wrap = new VariableWrap(10);
        foreach (var definition in Services.Presentation.DefinitionsOf(descriptor.Kind!)
            .Where(d => d.Ref == selected || d.Origin == PackOrigin.User || BuiltInPresentationCatalog.IsPrimary(d.Ref))
            .Where(d => d.Plan is not EffectPlan effect || effect.Supports(slot)))
        {
            var reference = definition.Ref;
            var isSelected = selected == reference;
            var displayName = SurfaceText.PresentationName(definition);
            var displayDescription = SurfaceText.PresentationDescription(definition);
            var descriptionText = slot != PresentationSlots.Theme && displayDescription is { Length: > 0 } description
                ? UI.WrappedText(description, "caption")
                : null;
            var labels = UI.V(2,
                UI.Wrap(4,
                    UI.Text(displayName, "control", maxLines: 1).Tip(displayName),
                    isSelected ? UI.Badge(UI.T("Common.Selected", "Selected"), "accent") : null),
                descriptionText,
                UI.H(4,
                    definition.Origin == PackOrigin.User
                        ? UI.Badge(UI.T("Customize.FromPack", "Pack"))
                        : null,
                    AppearancePerformanceLabel(definition) is { } performance
                        ? UI.Badge(performance)
                        : null,
                    definition.Diagnostics.Count > 0
                        ? UI.Badge(UI.T("Customize.Warnings", "Warnings"), "warning")
                        : null));

            var card = new Button
            {
                Content = new Border
                {
                    Child = slot == PresentationSlots.Theme
                        ? UI.Grid("auto", "auto,*", AppearanceDefinitionPreview(slot, definition).At(0, 0), labels.Margin(8, 0, 0, 0).At(0, 1))
                        : UI.V(8, AppearanceDefinitionPreview(slot, definition), labels),
                    Background = ThemeRuntime.Current.Brush("surface1"),
                    CornerRadius = new CornerRadius(slot == PresentationSlots.Theme ? 8 : 12),
                    Padding = new Thickness(10),
                },
                Width = slot == PresentationSlots.Theme ? 164
                    : slot == PresentationSlots.ControlSkin ? 320 : 176,
                MinHeight = slot == PresentationSlots.Theme ? 72
                    : slot == PresentationSlots.ControlSkin ? 240 : 150,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(12),
                Background = ThemeRuntime.Current.Brush("transparent"),
                BorderBrush = ThemeRuntime.Current.Brush(isSelected ? "borderSelected" : "borderSubtle"),
                BorderThickness = new Thickness(isSelected ? 2 : 1),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, displayName);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(card, isSelected ? UI.T("Common.Selected", "Selected") : string.Empty);
            ToolTipService.SetToolTip(
                card,
                string.IsNullOrWhiteSpace(displayDescription)
                    ? displayName
                    : $"{displayName}\n{displayDescription}");
            card.Click += (_, _) =>
            {
                if (isSelected)
                {
                    return;
                }

                Services.RunUserAction(
                    ApplyAppearanceDefinitionAsync(slot, reference),
                    "SettingsSurface.ApplyAppearanceDefinitionAsync",
                    UI.T("Customize.ApplyFailed", "Could not apply. Nothing was changed."));
            };
            wrap.Children.Add(card);
        }
        wrap.SizeChanged += (_, _) =>
        {
            if (wrap.ActualWidth <= 0) return;
            var preferred = slot == PresentationSlots.Theme ? 164d
                : slot == PresentationSlots.ControlSkin ? 320d : 176d;
            var columns = Math.Max(1, (int)((wrap.ActualWidth + 10) / (preferred + 10)));
            var width = Math.Min(slot == PresentationSlots.Theme ? 200
                    : slot == PresentationSlots.ControlSkin ? 360 : 280,
                Math.Max(1, (wrap.ActualWidth - (columns - 1) * 10) / columns));
            foreach (var card in wrap.Children.OfType<Button>()) card.Width = width;
        };

        var title = descriptor.Id == PresentationSlots.Typography
            ? UI.T("Settings.Presentation.Fonts", "Fonts")
            : descriptor.Id == PresentationSlots.ControlSkin
                ? UI.T("Settings.Presentation.ControlStyles", "Control Styles")
                : UI.T(descriptor.LabelKey, descriptor.LabelFallback);
        var sectionDescription = descriptor.Id == PresentationSlots.Theme
            ? UI.T("Settings.Theme.Desc", "Colour, material and shape.")
            : descriptor.Id == PresentationSlots.Typography
                ? UI.T("Settings.Presentation.Fonts.Desc", "Available fonts.")
                : descriptor.DescriptionFallback;
        return UI.Section(title, sectionDescription, wrap);
    }

    private FrameworkElement AppearanceDefinitionPreview(string slot, CompiledDefinition definition)
    {
        var theme = ThemeRuntime.Current;
        if (definition.Plan is TypographyPlan typography)
        {
            TextBlock Sample(string text, TypographyFace face, double size) => new()
            {
                Text = text, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(LocalPresentationFonts.Current.Register(face)),
                FontSize = size, Foreground = theme.Brush("textPrimary"), TextWrapping = TextWrapping.Wrap,
            };
            return UI.V(3, Sample("Aa · 123", typography.Heading, 12), Sample("日本語 · 한국어 · 中文", typography.Body, 10),
                Sample("0x20  01:23", typography.Mono, 9)).Margin(8);
        }
        if (definition.Plan is ControlSkinPlan skin)
            return UI.ControlSheet(skin);
        if (definition.Plan is EffectPlan effect)
            return PresentationEffects.Preview(effect, 82);
        if (slot == PresentationSlots.Theme)
            return ThemePreviewView.Create(definition.PlanAs<ThemePlan>(), 52);

        var accent = definition.PreviewAccent is { } previewAccent
            && ThemeColorText.TryParse(previewAccent, out var parsed)
                ? UI.Solid(parsed)
                : theme.Brush("surface2");
        var host = new Grid
        {
            Height = 82,
            Background = accent,
        };

        FrameworkElement content = slot switch
        {
            _ => UI.Text(SurfaceText.PresentationName(definition), "caption", maxLines: 1),
        };
        content.HorizontalAlignment = HorizontalAlignment.Center;
        content.VerticalAlignment = VerticalAlignment.Center;
        host.Children.Add(content);
        return new Border { Child = host, CornerRadius = new CornerRadius(8) };
    }

    private static string? AppearancePerformanceLabel(CompiledDefinition definition) =>
        definition.Performance.Tier switch
        {
            "static" => UI.T("Customize.Performance.Static", "Static"),
            "heavy" => UI.T("Customize.Performance.Demanding", "More demanding"),
            _ => null,
        };

    private async Task ApplyAppearanceDefinitionAsync(string slot, DefinitionRef reference)
    {
        if (Services.Presentation.Resolve(slot, PresentationContext.Global).Definition == reference)
        {
            return;
        }

        var session = Services.Presentation.BeginPreview(PresentationContext.Global);
        session.Select(slot, ScopeKind.Global, reference);
        var result = await session.ApplyAsync().ConfigureAwait(true);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                result.Message ?? UI.T("Customize.ApplyFailed", "Could not apply. Nothing was changed."));
        }

        Services.Toast(UI.T("Customize.Applied", "Customization applied"), "success");
    }

    private UIElement SystemHealthSummary()
    {
        var metrics = new VariableWrap(
            6,
            UI.Badge(UI.F("Settings.Health.Profiles", "{0} Profiles", _vm.TotalProfilesCount)),
            UI.Badge(UI.F("Settings.Health.Media", "{0} media", _vm.ActiveMediaCount)),
            UI.Badge(UI.F("Settings.Health.PendingFaces", "{0} faces to review", _vm.UnresolvedFaceCount),
                _vm.UnresolvedFaceCount > 0 ? "warning" : "success"));

        return UI.Section(
            UI.T("Settings.SystemHealth.Title", "System health"),
            UI.T(
                "Settings.SystemHealth.Desc",
                "Vault integrity, storage and repair diagnostics. Open details only when you need them."),
            metrics,
            UI.Button(
                UI.T("Settings.VaultHealth.Open", "Open Vault health"),
                () => Services.Navigation.Navigate(
                    new SettingsRoute(SettingsSection.Vault, SettingsSubsection.VaultHealth)),
                ButtonKind.Secondary,
                "icon.status.health"));
    }

    private UIElement Language()
    {
        var theme = ThemeRuntime.Current;
        var choices = UI.V(6);
        choices.HorizontalAlignment = HorizontalAlignment.Stretch;
        foreach (var language in _vm.AvailableLanguages)
        {
            var selected = _vm.IsLanguageSelected(language.Code);
            var flag = BrandAssets.Image(
                $"ms-appx:///Assets/Flags/{language.FlagAssetName}.png",
                28,
                language.NativeName);
            flag.Height = 18;

            var check = UI.Text(selected ? "✓" : string.Empty, "control", selected ? "accent" : null);
            check.Width = 20;
            check.TextAlignment = TextAlignment.Center;

            var content = UI.Grid(
                "auto",
                "auto,*,auto",
                flag.At(0, 0),
                UI.Text(language.NativeName, "control").At(0, 1),
                check.At(0, 2));
            content.ColumnSpacing = 10;

            var row = new Button
            {
                Content = content,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = 44,
                Padding = new Thickness(12, 8, 12, 8),
                CornerRadius = new CornerRadius(theme.Tokens.Number("radiusControl", 8)),
                Background = theme.Brush(selected ? "surface3" : "surface2"),
                BorderBrush = theme.Brush(selected ? "borderSelected" : "borderSubtle"),
                BorderThickness = new Thickness(2),
                Command = _vm.SelectLanguageCommand,
                CommandParameter = language.Code,
                KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, language.NativeName);
            choices.Children.Add(row);
        }

        return UI.V(
            12,
            UI.Text(
                UI.T("Settings.Language.Desc", "Choose the language used by naut."),
                "body-muted"),
            choices);
    }

    private UIElement PeopleOrganization() => UI.V(
        16,
        UI.Section(
            UI.T("Settings.People", "People & faces"),
            UI.F("Settings.People.Pending", "{0} faces are waiting for review.", _vm.UnresolvedFaceCount),
            UI.Button(
                UI.T("Settings.OpenFaceReview", "Review faces"),
                null,
                ButtonKind.Primary,
                "icon.profile.face",
                _vm.NavigateToFaceReviewCommand)),
        UI.Section(
            UI.T("Settings.Organization.Title", "Organization"),
            UI.T(
                "Settings.Organization.Desc",
                "Create, rename, merge and safely delete categories and tags. Deleting never removes Profiles or media."),
            new VariableWrap(
                8,
                UI.Button(
                    UI.T("Settings.Categories.Title", "Categories"),
                    () => Services.Navigation.Navigate(
                        new SettingsRoute(SettingsSection.PeopleOrganization, SettingsSubsection.Categories)),
                    ButtonKind.Secondary, "icon.profile.category"),
                UI.Button(
                    UI.T("Settings.Tags.Title", "Tags"),
                    () => Services.Navigation.Navigate(
                        new SettingsRoute(SettingsSection.PeopleOrganization, SettingsSubsection.Tags)),
                    ButtonKind.Secondary, "icon.profile.tag"))));

    private UIElement OrganizationCategories()
    {
        var list = UI.V(8);
        var message = UI.WrappedText(string.Empty, "caption");
        var warning = UI.WrappedText(string.Empty, "caption", "danger");
        var addName = new TextBox
        {
            PlaceholderText = UI.T("Settings.Categories.New", "New category name"),
            Text = _vm.NewCategoryName,
            MinWidth = 260
        };
        addName.TextChanged += (_, _) => _vm.NewCategoryName = addName.Text;

        void Fill()
        {
            list.Children.Clear();
            foreach (var item in _vm.Categories)
            {
                var edit = new TextBox { Text = item.Name, MinWidth = 220 };
                item.EditName = item.Name;
                edit.TextChanged += (_, _) => item.EditName = edit.Text;
                var row = UI.Grid("auto", "*,auto",
                    UI.V(2,
                        edit,
                        UI.Text(UI.F("Settings.Organization.Usage", "Used by {0} Profiles", item.UsageCount), "caption")).At(0, 0),
                    UI.H(6,
                        UI.Button(UI.T("Common.Save", "Save"), null, ButtonKind.Ghost, "icon.action.edit", command: _vm.CommitRenameCategoryCommand, parameter: item),
                        UI.Button(UI.T("Common.Delete", "Delete"), null, ButtonKind.Destructive, "icon.action.delete", command: _vm.DeleteCategoryCommand, parameter: item)).At(0, 1));
                list.Children.Add(UI.Surface(row, Material.Grounded, 10, 10));
            }
        }

        void FillStatus()
        {
            message.Text = _vm.OrganizationMessage is null
                ? string.Empty
                : UI.T("Settings.Organization.Saved", "Organization changes saved.");
            message.Visibility = string.IsNullOrWhiteSpace(message.Text) ? Visibility.Collapsed : Visibility.Visible;

            warning.Text = _vm.OrganizationWarningMessage is null
                ? string.Empty
                : UI.T("Settings.Organization.Failed", "The organization change could not be saved. Resolve the conflict and try again.");
            warning.Visibility = string.IsNullOrWhiteSpace(warning.Text) ? Visibility.Collapsed : Visibility.Visible;
        }

        Fill();
        FillStatus();
        _sectionBag.Add(Observe.Collection(_vm.Categories, Fill));
        _sectionBag.Add(Observe.Props(
            _vm,
            FillStatus,
            nameof(SettingsViewModel.OrganizationMessage),
            nameof(SettingsViewModel.OrganizationWarningMessage)));

        return UI.V(12,
            UI.Button(
                UI.T("Common.Back", "Back"),
                () => Services.Navigation.Navigate(new SettingsRoute(SettingsSection.PeopleOrganization)),
                ButtonKind.Ghost, "icon.action.back"),
            UI.Wrap(6,
                addName,
                UI.Button(UI.T("Common.Add", "Add"), null, ButtonKind.Primary, "icon.action.add", command: _vm.CreateCategoryCommand)),
            message,
            warning,
            list);
    }

    private UIElement OrganizationTags()
    {
        var list = UI.V(8);
        var message = UI.WrappedText(string.Empty, "caption");
        var warning = UI.WrappedText(string.Empty, "caption", "danger");
        var addName = new TextBox
        {
            PlaceholderText = UI.T("Settings.Tags.New", "New tag name (comma to add multiple)"),
            Text = _vm.NewTagName,
            MinWidth = 260
        };
        addName.TextChanged += (_, _) => _vm.NewTagName = addName.Text;
        // K04.2: Enter commits the tag(s).
        addName.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                e.Handled = true;
                TaskObserver.Observe(_vm.CreateTagAsync(), "SettingsSurface.CreateTagAsync");
            }
        };

        void Fill()
        {
            list.Children.Clear();
            foreach (var item in _vm.Tags)
            {
                var edit = new TextBox { Text = item.Name, MinWidth = 220 };
                item.EditName = item.Name;
                edit.TextChanged += (_, _) => item.EditName = edit.Text;
                var row = UI.Grid("auto", "*,auto",
                    UI.V(2,
                        edit,
                        UI.Text(UI.F("Settings.Organization.Usage", "Used by {0} Profiles", item.UsageCount), "caption")).At(0, 0),
                    UI.H(6,
                        UI.Button(UI.T("Common.Save", "Save"), null, ButtonKind.Ghost, "icon.action.edit", command: _vm.CommitRenameTagCommand, parameter: item),
                        UI.Button(UI.T("Common.Delete", "Delete"), null, ButtonKind.Destructive, "icon.action.delete", command: _vm.DeleteTagCommand, parameter: item)).At(0, 1));
                list.Children.Add(UI.Surface(row, Material.Grounded, 10, 10));
            }
        }

        void FillStatus()
        {
            message.Text = _vm.OrganizationMessage is null
                ? string.Empty
                : UI.T("Settings.Organization.Saved", "Organization changes saved.");
            message.Visibility = string.IsNullOrWhiteSpace(message.Text) ? Visibility.Collapsed : Visibility.Visible;

            warning.Text = _vm.OrganizationWarningMessage is null
                ? string.Empty
                : UI.T("Settings.Organization.Failed", "The organization change could not be saved. Resolve the conflict and try again.");
            warning.Visibility = string.IsNullOrWhiteSpace(warning.Text) ? Visibility.Collapsed : Visibility.Visible;
        }

        Fill();
        FillStatus();
        _sectionBag.Add(Observe.Collection(_vm.Tags, Fill));
        _sectionBag.Add(Observe.Props(
            _vm,
            FillStatus,
            nameof(SettingsViewModel.OrganizationMessage),
            nameof(SettingsViewModel.OrganizationWarningMessage)));

        return UI.V(12,
            UI.Button(
                UI.T("Common.Back", "Back"),
                () => Services.Navigation.Navigate(new SettingsRoute(SettingsSection.PeopleOrganization)),
                ButtonKind.Ghost, "icon.action.back"),
            UI.Wrap(6,
                addName,
                UI.Button(UI.T("Common.Add", "Add"), null, ButtonKind.Primary, "icon.action.add", command: _vm.CreateTagCommand)),
            message,
            warning,
            list);
    }

    private UIElement Vault() => UI.V(
        16,
        SystemHealthSummary(),
        new VaultSettingsPanel(Services, _vm).Build());

    private UIElement About() => SettingsInformationView.Build(_vm, _sectionBag, () => Services.RunUserAction(
        InstallFromZipAsync(), "Settings.InstallFromZip", UI.T("Settings.Update.LocalFailed", "The local update could not be installed.")));

    private async Task InstallFromZipAsync()
    {
        var selected = await Services.PickFilesAsync(false, ".zip").ConfigureAwait(true);
        if (selected.Count == 0)
        {
            return;
        }

        var archivePath = selected[0];
        var inspection = await _vm.InspectLocalUpdateAsync(archivePath).ConfigureAwait(true);
        if (!inspection.IsAccepted)
        {
            Services.Toast(
                inspection.SafeError ?? UI.T("Settings.Update.LocalInvalid", "The selected ZIP is not an installable naut update."),
                "warning");
            return;
        }

        var confirmed = await Services.ConfirmAsync(
            UI.T("Settings.Update.LocalConfirmTitle", "Install local update?"),
            UI.F(
                "Settings.Update.LocalConfirmBody",
                "Install naut {0} ({1}) from the selected ZIP? The application will close and restart. Your Vault will not be modified.",
                inspection.ProductVersion ?? "?",
                inspection.RuntimeIdentifier ?? "?"),
            UI.T("Settings.Update.LocalConfirm", "Install update")).ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(inspection.PayloadSha256))
        {
            Services.Toast(
                UI.T("Settings.Update.LocalInvalid", "The selected ZIP is not an installable naut update."),
                "warning");
            return;
        }

        var result = await _vm.InstallLocalUpdateAsync(
            archivePath,
            inspection.PayloadSha256,
            userConfirmed: true).ConfigureAwait(true);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                result.SafeError ?? UI.T("Settings.Update.LocalFailed", "The local update could not be installed."));
        }
    }

    private UIElement Activity(ActivityViewModel activity) => SettingsActivityView.Build(activity, _sectionBag);

    private UIElement Trash(TrashViewModel trash)
    {
        var list = UI.V(6);
        var confirm = UI.V(8);
        var feedback = UI.WrappedText(string.Empty, "caption", "accent");
        var loadMore = UI.Button(
            UI.T("Common.LoadMore", "Load more"),
            null,
            ButtonKind.Ghost,
            command: trash.LoadMoreCommand);

        void Fill()
        {
            list.Children.Clear();
            foreach (var item in trash.Items)
            {
                var isProfile = string.Equals(
                    item.EntityType,
                    "Profile",
                    StringComparison.OrdinalIgnoreCase);
                var typeLabel = isProfile
                    ? UI.T("Settings.Trash.Profile", "Profile")
                    : UI.T("Settings.Trash.Media", "Media");
                var permanentDeletionAt = TrashRetentionPolicy.PermanentDeletionAt(item.TrashedAtUtc);
                var remaining = permanentDeletionAt - DateTimeOffset.UtcNow;
                var remainingDays = Math.Max(1, (int)Math.Ceiling(remaining.TotalDays));
                var retentionText = remaining <= TimeSpan.Zero
                    ? UI.T("Trash.Retention.Due", "Scheduled for automatic permanent deletion.")
                    : UI.F("Trash.Retention.Remaining", "Deletes automatically in {0} day(s).", remainingDays);

                var restoreInProgress = item.State is TrashEntryState.RestoreExecuting
                    or TrashEntryState.RestoreFinalizing;
                if (restoreInProgress)
                {
                    retentionText = UI.T(
                        "Trash.Restore.Pending",
                        "Restore is still incomplete. Try again; naut will also continue it safely the next time it starts.");
                }

                var restoreButton = UI.Button(
                    restoreInProgress
                        ? UI.T("Trash.Restore.Retry", "Retry restore")
                        : UI.T("Trash.Restore", "Restore"),
                    null,
                    command: trash.RestoreItemCommand,
                    parameter: item);
                var deleteButton = UI.Button(
                    UI.T("Trash.Delete", "Delete permanently"),
                    null,
                    ButtonKind.Destructive,
                    command: trash.PurgeItemCommand,
                    parameter: item);
                deleteButton.IsEnabled = !restoreInProgress;

                var itemActions = UI.Wrap(6, restoreButton, deleteButton);
                itemActions.HorizontalAlignment = HorizontalAlignment.Right;
                var itemDetails = UI.V(2,
                    UI.Text(item.DisplayName, "body-strong", maxLines: 1),
                    UI.Text($"{typeLabel} · {item.TrashedAtUtc.ToLocalTime():g}", "caption"),
                    UI.WrappedText(retentionText, "caption", "textMuted")
                        .Tip(UI.F("Trash.Retention.Date", "Scheduled deletion: {0:f}", permanentDeletionAt.ToLocalTime())));
                list.Children.Add(UI.Surface(
                    new ResponsiveForm(280, 8, itemDetails, itemActions),
                    Material.Grounded,
                    10,
                    12));
            }

            confirm.Children.Clear();
            if (trash.IsPurgeConfirmationActive)
            {
                confirm.Children.Add(UI.Surface(
                    UI.V(8,
                        UI.WrappedText(trash.PurgeConfirmationTitle ?? string.Empty, "body-strong"),
                        UI.WrappedText(trash.PurgeConfirmationMessage ?? string.Empty, "body"),
                        UI.Wrap(8,
                            UI.Button(UI.T("Overlay.Cancel", "Cancel"), null, command: trash.CancelPurgeCommand),
                            UI.Button(trash.PurgeConfirmationConfirmLabel, null, ButtonKind.Destructive, command: trash.ConfirmPurgeCommand))),
                    Material.Deep,
                    12,
                    14));
            }

            feedback.Text = trash.HasError
                ? trash.ErrorMessage ?? string.Empty
                : trash.ActionMessage ?? string.Empty;
            feedback.Foreground = ThemeRuntime.Current.Brush(trash.HasError ? "textDanger" : "textAccent");
            feedback.Visibility = string.IsNullOrWhiteSpace(feedback.Text) ? Visibility.Collapsed : Visibility.Visible;
            loadMore.Visibility = trash.HasMoreItems ? Visibility.Visible : Visibility.Collapsed;
        }

        _sectionBag.Add(Observe.Collection(trash.Items, Fill));
        _sectionBag.Add(Observe.Props(trash, Fill));
        Fill();

        return UI.V(12,
            UI.WrappedText(
                UI.F(
                    "Trash.Desc",
                    "Items here can be restored. Permanent deletion asks first.",
                    TrashRetentionPolicy.RetentionDays),
                "body-muted"),
            feedback,
            confirm,
            list,
            loadMore,
            UI.Button(UI.T("Trash.Empty", "Empty Trash"), null, ButtonKind.Destructive, command: trash.EmptyTrashCommand));
    }

    private UIElement Health(LibraryHealthViewModel health)
    {
        var findings = UI.V(8);
        var status = UI.Text(string.Empty, "section-title");
        var metrics = UI.Text(string.Empty, "body");
        var metricsStatus = UI.WrappedText(string.Empty, "caption");
        var feedback = UI.WrappedText(string.Empty, "caption", "accent");
        var repair = UI.V(8);
        var scanProgress = UI.WrappedText(string.Empty, "caption");
        var check = UI.Button(UI.T("Health.Check", "Check Vault"), null, ButtonKind.Primary);
        var modes = new MenuFlyout();
        var standard = new MenuFlyoutItem { Text = UI.T("Health.Standard", "Standard check") };
        standard.Click += (_, _) => health.RunHealthCheckCommand.Execute(null);
        var deep = new MenuFlyoutItem { Text = UI.T("Health.Deep", "Deep check") };
        deep.Click += (_, _) => health.RunDeepHealthCheckCommand.Execute(null);
        modes.Items.Add(standard);
        modes.Items.Add(deep);
        check.Flyout = modes;
        var actionsBar = UI.Wrap(8, check,
            UI.Button(UI.T("Health.RepairVault", "Repair Vault"), null, command: health.RepairVaultCommand),
            UI.Button(UI.T("Health.VisualOrder.Prepare", "Organize Media"), null, command: health.PrepareVisualOrderCommand),
            UI.Button(UI.T("Health.ClearAllCache", "Clear All Cache"), null, command: health.ClearCacheCommand));
        var cancel = UI.Button(UI.T("Overlay.Cancel", "Cancel"), null, ButtonKind.Ghost, command: health.CancelScanCommand);
        var cancelOrder = UI.Button(UI.T("Health.VisualOrder.Cancel", "Cancel pending order"), null, ButtonKind.Ghost, command: health.CancelVisualOrderCommand);
        var clearResults = UI.Button(UI.T("Health.ClearAllResults", "Clear All Results"), null, ButtonKind.Ghost, command: health.ClearResultsCommand);
        health.RestartForVisualOrderAsync = async () =>
        {
            if (Services.RequestVisualOrderRestartAsync is { } restart)
            {
                var result = await restart().ConfigureAwait(true);
                if (!result.Succeeded) Services.Toast(result.SafeErrorDetail ?? UI.T("Vault.RestartFailed.Title", "Restart required"), "warning");
            }
        };

        void Fill()
        {
            var busy = health.IsLoading || health.IsBackgroundUpdating;
            actionsBar.IsHitTestVisible = !busy;
            cancel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            cancelOrder.Visibility = health.HasPendingVisualOrder && !busy ? Visibility.Visible : Visibility.Collapsed;
            clearResults.Visibility = !busy && (health.HasScanResults || health.ActionFeedbackMessage is not null) ? Visibility.Visible : Visibility.Collapsed;
            status.Text = !health.HasScanResults
                ? UI.T("Settings.Health.NoResults", "Run a check to see current findings.")
                : health.HealthFindingCount == 0
                ? UI.T("Health.Status.Healthy", "Healthy")
                : UI.T("Health.Status.Attention", "Needs attention");
            metrics.Visibility = health.Metrics is null ? Visibility.Collapsed : Visibility.Visible;
            metricsStatus.Text = health.MetricsStatus ?? string.Empty;
            metricsStatus.Visibility = health.MetricsStatus is null ? Visibility.Collapsed : Visibility.Visible;
            metrics.Text = UI.F(
                "Health.Metrics",
                "{0} media · {1} catalog · {2} / {3} cache · {4} trash",
                health.ManagedMediaBytesFormatted,
                health.DatabaseBytesFormatted,
                health.CacheTotalBytesFormatted,
                health.CacheQuotaBytesFormatted,
                health.TrashBytesFormatted)
                + $"\nMedia assets {health.MediaAssetBytesFormatted} · Temporary/staging {health.TemporaryBytesFormatted}";
            feedback.Text = health.HasError
                ? health.ErrorMessage ?? string.Empty
                : health.ActionFeedbackMessage ?? string.Empty;
            feedback.Foreground = ThemeRuntime.Current.Brush(health.HasError ? "textDanger" : "textAccent");
            feedback.Visibility = string.IsNullOrWhiteSpace(feedback.Text) ? Visibility.Collapsed : Visibility.Visible;



            findings.Children.Clear();
            foreach (var group in health.FindingGroups)
            {
                foreach (var finding in group.Findings)
                {
                    var actions = UI.Wrap(4);
                    if (finding.ProfileId is { } profileId
                        && finding.Code.StartsWith(HealthFindingCode.ProfileTextPrefix, StringComparison.Ordinal))
                    {
                        actions.Children.Add(UI.Button(UI.T("Home.OpenProfile", "Open Profile"),
                            () => Services.Navigation.Navigate(new ProfileRoute(profileId)), ButtonKind.Ghost));
                    }
                    if (finding.RecoveryAvailable)
                        actions.Children.Add(UI.Button(UI.T("Health.RestoreOriginal", "Restore original"), () =>
                            Services.RunUserAction(PickOriginalAsync(finding), "Health.RestoreOriginal",
                                "The recovery source could not be opened."), ButtonKind.Ghost));
                    foreach (var action in finding.ImportActions ?? [])
                    {
                        var label = action switch
                        {
                            HealthImportAction.CompleteCleanup => UI.T("Health.Import.Cleanup", "Complete cleanup"),
                            HealthImportAction.CleanupTemporary => UI.T("Health.Import.CleanupTemporary", "Clean temporary files"),
                            HealthImportAction.Resume => UI.T("Health.Import.Resume", "Resume"),
                            HealthImportAction.Retry => UI.T("Health.Import.Retry", "Retry"),
                            _ => UI.T("Health.Import.Cancel", "Cancel import"),
                        };
                        actions.Children.Add(UI.Button(label, () => health.ImportActionCommand.Execute((finding, action)), ButtonKind.Ghost));
                    }
                    findings.Children.Add(UI.Grid("auto,auto", "*,auto",
                        UI.V(3,
                            UI.Text(finding.Code, "micro", "textMuted"),
                            UI.WrappedText(finding.Summary, "body")).At(0, 0),
                        finding.RepairAvailable
                            ? UI.Button(UI.T("Health.Repair", "Repair…"), () =>
                            {
                                health.SelectFindingCommand.Execute(finding);
                                health.PrepareRepairCommand.Execute(null);
                            }).At(0, 1)
                            : null,
                        actions.At(1, 0)));
                }
            }

            repair.Children.Clear();
            if (health.HasPendingRepair)
            {
                repair.Children.Add(UI.Surface(
                    UI.V(8,
                        UI.WrappedText(health.RepairConfirmationText, "body"),
                        UI.H(8,
                            UI.Button(UI.T("Overlay.Cancel", "Cancel"), null, command: health.CancelRepairCommand),
                            UI.Button(UI.T("Health.Confirm", "Repair"), null, ButtonKind.Primary, command: health.ConfirmRepairCommand))),
                    Material.Deep,
                    12,
                    14));
            }
        }

        async Task PickOriginalAsync(HealthFinding finding)
        {
            var source = finding.RecoveryRequiresFolder
                ? await Services.PickFolderAsync()
                : (await Services.PickFilesAsync(false)).SingleOrDefault();
            if (source is not null) await health.PrepareOriginalRecoveryAsync(finding, source);
        }

        _sectionBag.Add(Observe.Props(health, () => scanProgress.Text = health.ScanProgressText ?? string.Empty,
            nameof(health.ScanProgressText)));
        _sectionBag.Add(Observe.Props(health, Fill, nameof(health.HasScanResults), nameof(health.HealthFindingCount),
            nameof(health.Metrics), nameof(health.MetricsStatus), nameof(health.ActionFeedbackMessage),
            nameof(health.HasError), nameof(health.ErrorMessage), nameof(health.HasPendingRepair), nameof(health.RepairConfirmationText),
            nameof(health.IsLoading), nameof(health.IsBackgroundUpdating), nameof(health.HasPendingVisualOrder)));
        _sectionBag.Add(Observe.Collection(health.FindingGroups, Fill));
        Fill();

        return UI.V(12,
            status,
            metrics,
            metricsStatus,
            scanProgress,
            feedback,
            actionsBar,
            UI.Wrap(8, cancel, cancelOrder, clearResults),
            UI.Text(UI.T("Health.VisualOrder.Note", "Group similar images and videos by filename. Naut restarts only if files need renaming."), "caption"),
            UI.Text(UI.T("Health.CacheNote", "The cache only holds regenerable previews. Clearing it never touches your media."), "caption"),
            repair,
            findings,
            PresentationHealth());
    }

    private FrameworkElement PresentationHealth()
    {
        var diagnostics = UI.V(6);
        foreach (var pack in Services.Presentation.Packs)
            foreach (var diagnostic in pack.Diagnostics)
                diagnostics.Children.Add(UI.WrappedText($"{pack.Manifest.Name} · {diagnostic.Code} · {diagnostic.Subject}: {diagnostic.Detail}",
                    "caption", diagnostic.IsError ? "danger" : "warning"));
        if (diagnostics.Children.Count == 0) diagnostics.Children.Add(UI.Text(UI.T("Settings.Presentation.Healthy", "Presentation packs are ready."), "caption"));
        return UI.Section(UI.T("Settings.Presentation.Title", "Presentation"), null, diagnostics);
    }

    public override void Dispose()
    {
        _sectionBag.Dispose();
        base.Dispose();
    }
}
