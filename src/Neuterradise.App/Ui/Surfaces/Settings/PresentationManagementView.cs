using System.IO;
using System.Net.Http;
using Neuterradise.App.SystemServices.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Neuterradise.App.Design.Themes;
using Neuterradise.App.Localization;
using Neuterradise.App.Presentation;

namespace Neuterradise.App.Ui;

public sealed class PresentationManagementView
{
    internal const string DefaultTab = "packs";

    private static readonly HashSet<string> Tabs = new(StringComparer.Ordinal)
    {
        "fonts",
        "frames",
        "backdrops",
        "effects",
        "packs",
    };

    private readonly AppServices _services;
    private readonly StackPanel _editor = UI.V(10);
    private readonly Action<string>? _tabChanged;
    private string _tab;
    private readonly Dictionary<string, OfficialPackOffer> _officialOffers = new(StringComparer.Ordinal);
    private bool _officialBusy;

    public PresentationManagementView(AppServices services, string? selectedTab = null, Action<string>? tabChanged = null)
    {
        _services = services;
        _tabChanged = tabChanged;
        _tab = selectedTab is not null && Tabs.Contains(selectedTab) ? selectedTab : DefaultTab;
        Render();
    }

    public FrameworkElement View => _editor;

    private void Run(Task task, string context, string message) =>
        _services.RunUserAction(task, context, message);

    private void Render()
    {
        _editor.Children.Clear();
        var assets = UI.Wrap(6);
        var components = UI.Wrap(6);
        foreach (var (id, key, fallback) in new[]
        {
            (DefaultTab, "Settings.Presentation.PacksAdvanced", "Packs / Advanced"),
            ("effects", "Settings.Presentation.Effects", "Effects"),
            ("fonts", "Settings.Presentation.Fonts", "Fonts"),
            ("frames", "Settings.Presentation.Frames", "Frames"),
            ("backdrops", "Settings.Presentation.Backdrops", "Backdrops"),
        })
        {
            var value = id;
            var tabs = id is "fonts" or "frames" or "backdrops" ? assets : components;
            tabs.Children.Add(UI.Chip(UI.T(key, fallback), _tab == value, () => SelectTab(value)));
        }

        _editor.Children.Add(UI.V(4,
            UI.Text(UI.T("Settings.Presentation.Library.Title", "Installed component library"), "card-title"),
            UI.WrappedText(UI.T("Settings.Presentation.Library.Notice",
                "Preview and manage imported files here. Choose Theme, Font and Control Style in Appearance; select other components in Customize."), "body")));
        _editor.Children.Add(UI.V(4,
            UI.Text(UI.T("Settings.Presentation.Components", "Pack components"), "micro", "textMuted"), components,
            UI.Text(UI.T("Settings.Presentation.Assets", "Importable assets"), "micro", "textMuted").Margin(0, 4, 0, 0), assets));
        if (_tab == DefaultTab)
        {
            RenderPacksAdvanced();
            return;
        }

        RenderLibrary();
    }

    private void SelectTab(string tab)
    {
        if (_tab == tab)
        {
            return;
        }

        _tab = tab;
        _tabChanged?.Invoke(tab);
        Render();
    }

    private void RenderLibrary()
    {
        var actions = LibraryActions();
        if (actions.Children.Count > 0)
        {
            _editor.Children.Add(actions);
        }
        if (_tab is "fonts" or "frames" or "backdrops")
            _editor.Children.Add(UI.WrappedText(
                UI.T("Settings.Presentation.DeleteHelp", "Individual fonts, frames and backdrops imported as files can be deleted here. .ntpack, ZIP and folder packs stay in Packs / Advanced; built-in components cannot be deleted. Removing a file in use resets its appearance binding, not Profile or media data."),
                "caption", "textMuted"));

        var definitions = DefinitionsForCurrentTab().ToList();
        var frameGrid = UI.Grid(string.Empty, "*,*,*");
        frameGrid.ColumnSpacing = 10;
        frameGrid.RowSpacing = 10;
        Panel cards = _tab == "frames" ? frameGrid : new VariableWrap(10);
        foreach (var definition in definitions)
        {
            var name = SurfaceText.PresentationName(definition);
            var description = SurfaceText.PresentationDescription(definition);
            var isDefault = PresentationSlots.All.Any(slot => slot.Default == definition.Ref);
            var pack = _services.Presentation.Packs.FirstOrDefault(item => item.PackId == definition.Ref.PackId);
            var isStandaloneAsset = pack?.IsStandaloneAsset == true
                && pack.Manifest.Definitions.Count == 1
                && pack.Manifest.Definitions[0].Id == definition.Ref.DefinitionId;
            var badges = UI.Wrap(
                4,
                isDefault ? UI.Badge(UI.T("Settings.Presentation.Default", "Default"), "accent") : null,
                UI.Badge(
                    definition.Origin == PackOrigin.User
                        ? UI.T("Settings.Presentation.User", "User")
                        : UI.T("Settings.Presentation.BuiltIn", "Built-in"),
                    definition.Origin == PackOrigin.User ? "accent" : "neutral"),
                UI.Badge(KindLabel(definition.Kind)),
                definition.Origin == PackOrigin.User
                    ? UI.Badge(isStandaloneAsset
                        ? UI.T("Settings.Presentation.LocalAsset", "Individual file")
                        : UI.T("Settings.Presentation.PackManaged", "Pack-managed"))
                    : null,
                definition.Plan is EffectPlan effect
                    ? UI.Badge(EffectChannelLabel(effect.Channel))
                    : null);

            var body = UI.V(
                7,
                LibraryPreview(definition),
                UI.Text(name, "card-title", maxLines: 2).Tip(name),
                string.IsNullOrWhiteSpace(description)
                    ? UI.Text(KindDescription(definition.Kind), "caption", "textMuted", maxLines: 2)
                    : UI.WrappedText(description, "caption"),
                badges,
                isStandaloneAsset
                    ? UI.Button(
                        UI.T("Settings.Presentation.DeleteAsset", "Delete file"),
                        () => Run(RemoveAsync(definition.Ref.PackId, name, _services.Presentation.CountUsages(definition.Ref.PackId), standaloneAsset: true),
                            "PresentationManagementView.DeleteAsset",
                            UI.T("Settings.Presentation.DeleteFailed", "The file could not be removed.")),
                        ButtonKind.Destructive,
                        "icon.action.delete")
                    : null);

            var card = UI.Surface(body, Material.Raised, 12, 12);
            if (_tab == "frames")
            {
                var index = cards.Children.Count;
                if (index % 3 == 0) frameGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetRow(card, index / 3);
                Grid.SetColumn(card, index % 3);
            }
            card.MinHeight = 218;
            if (_tab != "frames") card.Width = 224;
            cards.Children.Add(card);
        }

        if (cards is VariableWrap wrap)
            wrap.SizeChanged += (_, _) =>
            {
                if (wrap.ActualWidth <= 0) return;
                var columns = Math.Max(1, (int)((wrap.ActualWidth + 10) / 234));
                var width = Math.Min(300, Math.Max(1, (wrap.ActualWidth - (columns - 1) * 10) / columns));
                foreach (var card in wrap.Children.OfType<FrameworkElement>()) card.Width = width;
            };

        FrameworkElement libraryBody = definitions.Count == 0
            ? UI.Guidance(
                UI.T("Settings.Presentation.Empty.Title", "Nothing here yet"),
                UI.T("Settings.Presentation.Empty.Library", "No components installed."))
            : cards;

        _editor.Children.Add(UI.Section(
            CurrentLibraryTitle(),
            CurrentLibraryDescription(),
            libraryBody));
    }

    private VariableWrap LibraryActions()
    {
        var actions = UI.Wrap(8);
        if (_tab == "fonts")
        {
            actions.Children.Add(UI.Button(
                UI.T("Settings.Presentation.AddFont", "Add font…"),
                () => Run(
                    ImportAssetAsync(font: true),
                    "PresentationManagementView.ImportFont",
                    UI.T("Customize.InstallFailed", "This pack can't be installed")),
                ButtonKind.Secondary,
                "icon.action.add"));
        }

        if (_tab == "backdrops")
        {
            actions.Children.Add(UI.Button(
                UI.T("Settings.Presentation.AddBackdrop", "Add image or video…"),
                () => Run(
                    ImportAssetAsync(font: false),
                    "PresentationManagementView.ImportBackdrop",
                    UI.T("Customize.InstallFailed", "This pack can't be installed")),
                ButtonKind.Secondary,
                "icon.action.add"));
        }

        if (_tab == "frames")
        {
            actions.Children.Add(UI.Button(
                UI.T("Customize.Frame.AddCustom", "Add custom frame…"),
                () => Run(
                    ImportCustomFrameAsync(),
                    "PresentationManagementView.ImportFrame",
                    UI.T("Customize.Frame.AddFailedDetail", "The frame could not be installed. Check the image and try again.")),
                ButtonKind.Secondary,
                "icon.action.add"));
        }

        return actions;
    }

    private IEnumerable<CompiledDefinition> DefinitionsForCurrentTab()
    {
        var kind = _tab switch
        {
            "fonts" => DefinitionKinds.Typography,
            "frames" => DefinitionKinds.CoverFrame,
            "backdrops" => DefinitionKinds.Backdrop,
            "effects" => DefinitionKinds.Effect,
            _ => string.Empty,
        };

        var definitions = _services.Presentation.DefinitionsOf(kind)
            .Where(definition => definition.Origin == PackOrigin.User || BuiltInPresentationCatalog.IsPrimary(definition.Ref))
            .Where(definition => _tab != "frames"
                || definition.Origin != PackOrigin.BuiltIn
                || definition.PlanAs<FramePlan>().Frame.Id != "none");
        if (_tab == "backdrops")
            return definitions
                .OrderBy(BackdropLibraryOrder)
                .ThenBy(SurfaceText.PresentationName, StringComparer.CurrentCultureIgnoreCase);
        if (_tab == "frames")
            return definitions
                .OrderBy(FrameChoicePreview.Order)
                .ThenBy(SurfaceText.PresentationName, StringComparer.CurrentCultureIgnoreCase);
        return definitions
            .OrderBy(definition => definition.Origin)
            .ThenBy(SurfaceText.PresentationName, StringComparer.CurrentCultureIgnoreCase);
    }

    private static int BackdropLibraryOrder(CompiledDefinition definition) => definition.Ref.DefinitionId switch
    {
        "builtin.neuterradise.backdrop.none" => 0,
        "builtin.neuterradise.backdrop.night-chamber" => 1,
        "builtin.neuterradise.backdrop.archive-paper" => 2,
        "builtin.neuterradise.backdrop.tidal-glass" => 3,
        _ => definition.Origin == PackOrigin.User ? 100 : 50,
    };

    private string CurrentLibraryTitle() => _tab switch
    {
        "fonts" => UI.T("Settings.Presentation.Fonts", "Fonts"),
        "frames" => UI.T("Settings.Presentation.Frames", "Frames"),
        "backdrops" => UI.T("Settings.Presentation.Backdrops", "Backdrops"),
        "effects" => UI.T("Settings.Presentation.Effects", "Effects"),
        _ => UI.T("Settings.Presentation.Fonts", "Fonts"),
    };

    private string CurrentLibraryDescription() => _tab switch
    {
        "fonts" => UI.T("Settings.Presentation.Fonts.ImportHelp", "Add a .ttf or .otf font. Choose it in Appearance → Fonts."),
        "frames" => UI.T("Settings.Presentation.Frames.ImportHelp", "Add a square .png or .webp, 256–4096 px, with a transparent center. Choose it in Profile Customize → Frames."),
        "backdrops" => UI.T("Settings.Presentation.Backdrops.ImportHelp", "Add .png, .jpg, .jpeg, .webp or .mp4. Choose it in Home or Profile Customize → Backdrops."),
        "effects" => UI.T("Settings.Presentation.Effects.PackHelp", "Add custom effects in Packs / Advanced; choose them in Customize."),
        _ => string.Empty,
    };

    private static string KindLabel(string kind) => kind switch
    {
        DefinitionKinds.Theme => UI.T("Customize.Theme", "Theme"),
        DefinitionKinds.Typography => UI.T("Customize.Typography", "Typography"),
        DefinitionKinds.ControlSkin => UI.T("Customize.ControlSkin", "Control Skin"),
        DefinitionKinds.Backdrop => UI.T("Customize.Profile.Backdrop", "Backdrop"),
        DefinitionKinds.CoverFrame => UI.T("Customize.Profile.Frame", "Frame"),
        DefinitionKinds.Effect => UI.T("Settings.Presentation.Effects", "Effects"),
        DefinitionKinds.HomeLayout => UI.T("Customize.Home.Layout", "Home Layout"),
        DefinitionKinds.SpotlightStyle => UI.T("Customize.Home.Spotlight", "Spotlight"),
        DefinitionKinds.GalleryLayout => UI.T("Customize.Gallery.Layout", "Gallery Layout"),
        DefinitionKinds.ProfileCard => UI.T("Customize.Profile.Card", "Card"),
        DefinitionKinds.ProfileLayout => UI.T("Customize.Profile.Layout", "Profile Layout"),
        DefinitionKinds.ProfileMediaLayout => UI.T("Customize.Profile.MediaLayout", "Media Layout"),
        _ => kind,
    };

    private static string KindDescription(string kind) => kind switch
    {
        DefinitionKinds.Effect => UI.T("Customize.Definition.EffectDescription", "Animated visual effect."),
        DefinitionKinds.Backdrop => UI.T("Customize.Definition.BackdropDescription", "Background style."),
        DefinitionKinds.CoverFrame => UI.T("Customize.Definition.FrameDescription", "Cover frame style."),
        DefinitionKinds.Typography => UI.T("Customize.Definition.TypographyDescription", "Typography preset."),
        DefinitionKinds.ControlSkin => UI.T("Customize.Definition.ControlDescription", "Control appearance."),
        _ => UI.T("Customize.Definition.LayoutDescription", "Presentation layout."),
    };

    private FrameworkElement LibraryPreview(CompiledDefinition definition)
    {
        var theme = ThemeRuntime.Current;
        if (definition.Plan is FramePlan frame)
            return new Grid
            {
                Height = 92,
                Children = { FrameChoicePreview.Create(frame, 92).Align(HorizontalAlignment.Center, VerticalAlignment.Center) },
            };
        if (definition.Plan is EffectPlan effect)
            return new Border
            {
                Child = PresentationEffects.Preview(effect, 92),
                Height = 92,
                CornerRadius = new CornerRadius(8),
                Background = theme.Brush("canvas"),
            };
        if (definition.Plan is BackdropPlan backdrop)
            return new Border
            {
                Child = BackdropView.Preview(backdrop, 92),
                Height = 92,
                CornerRadius = new CornerRadius(8),
                Background = theme.Brush("canvas"),
            };
        if (definition.Plan is TypographyPlan typography)
        {
            TextBlock Sample(string text, TypographyFace face, double size) => new()
            {
                Text = text,
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(LocalPresentationFonts.Current.Register(face)),
                FontSize = size,
                Foreground = theme.Brush("textPrimary"),
            };
            var preview = UI.Surface(UI.V(3,
                Sample("Aa Naut", typography.Heading, 12),
                Sample("A Navigator for Your Things Worth Keeping", typography.Body, 11)),
                Material.Grounded, 8, 10);
            preview.Height = 92;
            return preview;
        }
        var schematic = new Grid { Height = 92, Background = theme.Brush("surface2") };
        schematic.Children.Add(new Border
        {
            Width = 74,
            Height = 48,
            CornerRadius = new CornerRadius(10),
            Background = theme.Brush(definition.PreviewAccent ?? "surface3"),
            BorderBrush = theme.Brush("borderSubtle"),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return new Border { Child = schematic, Height = 92, CornerRadius = new CornerRadius(8) };
    }

    private static string EffectChannelLabel(string channel) => channel switch
    {
        "particles" => UI.T("Customize.Effect.Channel.Particles", "Particles"),
        "lighting" => UI.T("Customize.Effect.Channel.Light", "Light"),
        "surface" => UI.T("Customize.Effect.Channel.Surface", "Surface"),
        "interaction" => UI.T("Customize.Effect.Channel.Interaction", "Interaction"),
        _ => UI.T("Customize.Effect.Channel.Atmosphere", "Atmosphere"),
    };

    private void RenderPacksAdvanced()
    {
        var actions = UI.Wrap(
            8,
            UI.Button(
                UI.T("Customize.InstallFile", "Install from file…"),
                () => Run(
                    InstallAsync(folder: false),
                    "PresentationManagementView.InstallFileAsync",
                    UI.T("Customize.InstallFailed", "This pack can't be installed")),
                ButtonKind.Primary,
                "icon.action.add"),
            UI.Button(
                UI.T("Customize.InstallFolder", "Install from folder…"),
                () => Run(
                    InstallAsync(folder: true),
                    "PresentationManagementView.InstallFolderAsync",
                    UI.T("Customize.InstallFailed", "This pack can't be installed")),
                ButtonKind.Secondary));

        var check = UI.Button(UI.T("Customize.Packs.CheckUpdates", "Check official pack updates"),
            () => Run(CheckOfficialUpdatesAsync(), "PresentationManagementView.CheckOfficialUpdates", UI.T("Customize.Packs.UpdateFailed", "Official pack update failed")),
            ButtonKind.Secondary);
        check.IsEnabled = !_officialBusy;
        actions.Children.Add(check);
        if (_officialOffers.Count > 0)
        {
            var updateAll = UI.Button(UI.T("Customize.Packs.UpdateAll", "Update all"),
                () => Run(UpdateOfficialAsync(_officialOffers.Values.ToArray()), "PresentationManagementView.UpdateAll", UI.T("Customize.Packs.UpdateFailed", "Official pack update failed")),
                ButtonKind.Primary);
            updateAll.IsEnabled = !_officialBusy;
            actions.Children.Add(updateAll);
        }
        var list = UI.V(10);
        foreach (var pack in _services.Presentation.Packs.Where(pack => !pack.IsStandaloneAsset || !pack.IsUsable).OrderBy(pack => pack.Origin))
        {
            var manifest = pack.Manifest;
            var errors = pack.Diagnostics.Count(diagnostic => diagnostic.IsError);
            if (pack.Origin == PackOrigin.BuiltIn)
            {
                list.Children.Add(UI.Surface(
                    UI.V(
                        4,
                        UI.H(
                            8,
                            UI.Text(UI.T("Settings.Presentation.BuiltInLibrary", "Naut Built-in Library"), "card-title"),
                            UI.Badge(UI.T("Settings.Presentation.ReadOnly", "Read-only"))),
                        UI.Text(
                            UI.T("Settings.Presentation.IncludedWithApp", "Included with the app"),
                            "caption",
                            "textMuted"),
                        errors > 0
                            ? UI.Badge(UI.F("Customize.Errors", "{0} problems", errors), "danger")
                            : null),
                    Material.Raised,
                    12,
                    14));
                continue;
            }

            var usages = _services.Presentation.CountUsages(manifest.PackId);
            var details = UI.V(
                3,
                UI.H(
                    8,
                    UI.Text(manifest.Name, "card-title"),
                    UI.Badge(UI.T("Customize.Installed", "Installed")),
                    errors > 0
                        ? UI.Badge(UI.F("Customize.Errors", "{0} problems", errors), "danger")
                        : null),
                manifest.Description is { Length: > 0 } description
                    ? UI.WrappedText(description, "body-muted")
                    : null,
                UI.Text(
                    UI.F(
                        "Settings.Presentation.AdvancedPackMeta",
                        "{0} · version {1} · {2} definitions · {3} assets · used in {4} places",
                        manifest.PackId,
                        manifest.Version,
                        manifest.Definitions.Count,
                        manifest.Assets.Count,
                        usages),
                    "caption"));

            var packId = manifest.PackId;
            var packActions = UI.Wrap(
                6,
                UI.Button(
                    UI.T("Customize.Export", "Export"),
                    () => Run(
                        ExportAsync(packId),
                        "PresentationManagementView.ExportAsync",
                        UI.T("Customize.ExportFailed", "The presentation pack could not be exported.")),
                    ButtonKind.Secondary),
                UI.Button(
                    UI.T("Customize.Remove", "Remove"),
                    () => Run(
                        RemoveAsync(packId, manifest.Name, usages),
                        "PresentationManagementView.RemoveAsync",
                        UI.T("Customize.RemoveFailed", "The presentation pack could not be removed.")),
                    ButtonKind.Destructive));

            if (pack.IsStandaloneAsset)
            {
                packActions.Children.Clear();
            }
            else if (manifest.MinContractVersion != PresentationContract.Version)
            {
                details.Children.Add(UI.WrappedText(UI.F("Settings.Presentation.ContractRecovery",
                    "This pack uses Contract {0}. Install a Contract {1} revision with the same ID to restore your choices.",
                    manifest.MinContractVersion, PresentationContract.Version), "caption", "warning"));
                packActions.Children.Insert(0, UI.Button(UI.T("Customize.InstallFile", "Install from file…"),
                    () => Run(InstallAsync(folder: false), "PresentationManagementView.InstallFileAsync",
                        UI.T("Customize.InstallFailed", "This pack can't be installed")), ButtonKind.Secondary));
            }
            if (_officialOffers.TryGetValue(packId, out var offer))
            {
                var update = UI.Button(UI.F("Customize.Packs.UpdateVersion", "Update to {0}", offer.AvailableVersion),
                    () => Run(UpdateOfficialAsync([offer]), "PresentationManagementView.UpdateOfficial", UI.T("Customize.Packs.UpdateFailed", "Official pack update failed")),
                    ButtonKind.Primary);
                update.IsEnabled = !_officialBusy;
                packActions.Children.Insert(0, update);
            }
            var problems = UI.V(2);
            foreach (var diagnostic in pack.Diagnostics.Take(6))
            {
                problems.Children.Add(UI.WrappedText(
                    $"{diagnostic.Code} · {diagnostic.Subject}: {diagnostic.Detail}",
                    "caption",
                    diagnostic.IsError ? "danger" : "warning"));
            }

            list.Children.Add(UI.Surface(
                UI.V(
                    8,
                    UI.Grid("auto", "*,auto", details.At(0, 0), packActions.At(0, 1)),
                    problems),
                Material.Raised,
                12,
                14));
        }

        _editor.Children.Add(UI.Section(
            UI.T("Settings.Presentation.PacksAdvanced", "Packs / Advanced"),
            UI.T(
                "Settings.Presentation.PacksAdvanced.FormatHelp",
                "Install .ntpack, .zip, or a folder with pack.json. Include schemaVersion 1, packId, version, a supported definition and relative asset paths. Scripts and executables are not allowed."),
            actions,
            list));
    }

    private static HttpClient CreateOfficialPackHttp() =>
        new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(5) };

    private async Task CheckOfficialUpdatesAsync()
    {
        if (_officialBusy) return;
        _officialBusy = true;
        _officialOffers.Clear();
        Render();
        try
        {
            using var http = CreateOfficialPackHttp();
            var result = await new OfficialPackUpdater(http, AppStatePaths.CreateProduction())
                .CheckAsync(_services.Presentation).ConfigureAwait(true);
            if (result.Error is not null)
                await _services.ConfirmAsync(UI.T("Customize.Packs.UpdateFailed", "Official pack update failed"),
                    result.Error, UI.T("Common.Ok", "OK")).ConfigureAwait(true);
            else
            {
                foreach (var offer in result.Offers) _officialOffers[offer.PackId] = offer;
                if (_officialOffers.Count == 0)
                    _services.Toast(UI.T("Customize.Packs.NoUpdates", "No compatible official pack updates found."), "success");
            }
        }
        finally { _officialBusy = false; Render(); }
    }

    private async Task UpdateOfficialAsync(IReadOnlyList<OfficialPackOffer> offers)
    {
        if (_officialBusy || offers.Count == 0) return;
        _officialBusy = true;
        Render();
        try
        {
            using var http = CreateOfficialPackHttp();
            var updater = new OfficialPackUpdater(http, AppStatePaths.CreateProduction());
            foreach (var offer in offers)
            {
                var result = await updater.ApplyAsync(_services.Presentation, offer).ConfigureAwait(true);
                if (!result.Succeeded)
                {
                    await _services.ConfirmAsync(UI.T("Customize.Packs.UpdateFailed", "Official pack update failed"),
                        result.Message ?? string.Join(Environment.NewLine, result.Diagnostics.Take(4).Select(d => d.Detail)),
                        UI.T("Common.Ok", "OK")).ConfigureAwait(true);
                    break;
                }
                _officialOffers.Remove(offer.PackId);
                _services.Toast(UI.F("Customize.Packs.Updated", "{0} updated to {1}", offer.Name, offer.AvailableVersion), "success");
            }
        }
        finally { _officialBusy = false; Render(); }
    }

    private async Task InstallAsync(bool folder)
    {
        string? source = folder
            ? await _services.PickFolderAsync().ConfigureAwait(true)
            : (await _services.PickFilesAsync(false, ".zip", ".ntpack").ConfigureAwait(true)).FirstOrDefault();
        if (source is null)
        {
            return;
        }

        var result = await _services.Presentation.InstallPackAsync(source, replaceExisting: false).ConfigureAwait(true);
        if (!result.Succeeded
            && result.Diagnostics.Any(diagnostic => diagnostic.Code == PackDiagnosticCodes.AlreadyInstalled)
            && await _services.ConfirmAsync(
                UI.T("Customize.ReplaceTitle", "Replace pack?"),
                UI.T("Customize.ReplaceBody", "A pack with this id is already installed. Replace it with this version?"),
                UI.T("Customize.Replace", "Replace")).ConfigureAwait(true))
        {
            result = await _services.Presentation.InstallPackAsync(source, replaceExisting: true).ConfigureAwait(true);
        }

        if (result.Succeeded)
        {
            _services.Toast(UI.F("Customize.Installed", "Installed", result.Pack?.Manifest.Name ?? string.Empty), "success");
        }
        else
        {
            var reason = result.Message
                ?? string.Join(
                    Environment.NewLine,
                    result.Diagnostics.Where(diagnostic => diagnostic.IsError).Take(4).Select(diagnostic => diagnostic.Detail));
            await _services.ConfirmAsync(
                UI.T("Customize.InstallFailed", "This pack can't be installed"),
                reason,
                UI.T("Common.Ok", "OK")).ConfigureAwait(true);
        }

        Render();
    }

    private async Task ExportAsync(string packId)
    {
        var destination = await _services.PickSaveFileAsync(
            packId,
            ".zip",
            UI.T("Customize.PackFile", "Presentation pack")).ConfigureAwait(true);
        if (destination is null)
        {
            return;
        }

        try
        {
            await _services.Presentation.ExportPackAsync(packId, destination).ConfigureAwait(true);
            _services.Toast(UI.T("Customize.Exported", "Pack exported"), "success");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _services.Toast(exception.Message, "danger");
        }
    }

    private async Task RemoveAsync(string packId, string name, int usages, bool standaloneAsset = false)
    {
        if (standaloneAsset && !_services.Presentation.Packs.Any(pack => pack.PackId == packId && pack.IsStandaloneAsset && pack.Manifest.Definitions.Count == 1))
            return;

        var message = usages > 0
            ? UI.F(
                "Customize.RemoveUsed",
                "{0} is used in {1} places. Those places will return to their built-in look. Your Profiles and media are not affected.",
                name,
                usages)
            : UI.F("Customize.RemoveBody", "Remove {0}? Your Profiles and media are not affected.", name);
        if (!await _services.ConfirmAsync(
            standaloneAsset
                ? UI.T("Settings.Presentation.DeleteTitle", "Delete imported file?")
                : UI.T("Customize.RemoveTitle", "Remove pack?"),
            message,
            standaloneAsset
                ? UI.T("Settings.Presentation.DeleteAsset", "Delete file")
                : UI.T("Customize.Remove", "Remove"),
            destructive: true).ConfigureAwait(true))
        {
            return;
        }

        var result = standaloneAsset
            ? await _services.Presentation.RemoveStandaloneAssetAsync(packId).ConfigureAwait(true)
            : await _services.Presentation.RemovePackAsync(packId).ConfigureAwait(true);
        _services.Toast(
            result.Removed
                ? standaloneAsset
                    ? UI.T("Settings.Presentation.AssetDeleted", "File removed")
                    : UI.T("Customize.Removed", "Pack removed")
                : result.Message ?? string.Empty,
            result.Removed ? "success" : "danger");
        PresentationBinder.ApplyGlobal(_services.Presentation);
        Render();
    }

    private async Task ImportCustomFrameAsync()
    {
        var source = (await _services.PickFilesAsync(false, ".png", ".webp").ConfigureAwait(true)).FirstOrDefault();
        if (source is null)
        {
            return;
        }

        try
        {
            using var package = CustomFrameImportBuilder.Build(source);
            var result = await _services.Presentation
                .InstallStandaloneAssetAsync(package.StagingPath)
                .ConfigureAwait(true);

            if (!result.Succeeded
                && result.Diagnostics.Any(diagnostic => diagnostic.Code == PackDiagnosticCodes.AlreadyInstalled)
                && _services.Presentation.Find(package.Definition) is not null)
            {
                _services.Toast(UI.T("Customize.Installed", "Installed"), "success");
                Render();
                return;
            }

            if (!result.Succeeded)
            {
                await _services.ConfirmAsync(
                    UI.T("Customize.Frame.AddFailedTitle", "Custom frame could not be added"),
                    UI.T("Customize.Frame.AddFailedDetail", "The frame could not be installed. Check the image and try again."),
                    UI.T("Common.Ok", "OK")).ConfigureAwait(true);
                return;
            }

            var installed = _services.Presentation.Find(package.Definition);
            if (installed is null)
            {
                await _services.ConfirmAsync(
                    UI.T("Customize.Frame.AddFailedTitle", "Custom frame could not be added"),
                    UI.T("Customize.Frame.AddUnavailable", "The frame was installed but is not available yet. Reopen Customize and try again."),
                    UI.T("Common.Ok", "OK")).ConfigureAwait(true);
                return;
            }

            _services.Toast(UI.F("Customize.Frame.Added", "Added custom frame {0}.", package.DisplayName), "success");
            Render();
        }
        catch (Exception exception) when (exception is InvalidDataException
                                           or IOException
                                           or UnauthorizedAccessException
                                           or ArgumentException)
        {
            await _services.ConfirmAsync(
                UI.T("Customize.Frame.AddFailedTitle", "Custom frame could not be added"),
                UI.T("Customize.Frame.AddFailedDetail", "The frame could not be installed. Check the image and try again."),
                UI.T("Common.Ok", "OK")).ConfigureAwait(true);
        }
    }

    private async Task ImportAssetAsync(bool font)
    {
        var source = (await _services.PickFilesAsync(
            false,
            font ? [".ttf", ".otf"] : [".png", ".jpg", ".jpeg", ".webp", ".mp4"]).ConfigureAwait(true)).FirstOrDefault();
        if (source is null)
        {
            return;
        }

        using var package = await Task.Run(() => font
            ? PresentationAssetImportBuilder.Font(source)
            : PresentationAssetImportBuilder.Backdrop(source)).ConfigureAwait(true);
        var result = await _services.Presentation.InstallStandaloneAssetAsync(package.StagingPath).ConfigureAwait(true);
        if (!result.Succeeded
            && !result.Diagnostics.Any(diagnostic => diagnostic.Code == PackDiagnosticCodes.AlreadyInstalled))
        {
            throw new InvalidDataException(
                result.Message
                ?? string.Join(
                    Environment.NewLine,
                    result.Diagnostics.Where(diagnostic => diagnostic.IsError).Select(diagnostic => diagnostic.Detail)));
        }

        _services.Toast(UI.T("Customize.Installed", "Installed"), "success");
        Render();
    }
}
