using System.Text.Json;
using Neuterradise.Release.Contracts;
using Neuterradise.App.SystemServices.Storage;

namespace Neuterradise.App.SystemServices.Updates;

public sealed record UpdateRecoveryPlan(
    Guid OperationId,
    string InstallRoot,
    string StagingRoot,
    string BackupRoot,
    string PayloadRoot,
    string ManifestAuthoritySha256,
    string Step,
    DateTimeOffset UpdatedAtUtc,
    string? FailureDetail = null,
    string? ReplacementDirectoryIdentity = null)
{
    private static readonly HashSet<string> ExactSteps = new(StringComparer.Ordinal)
    {
        "AbortedParentStillRunning",
        "DeferredShutdownDeadlineExpired",
        "StagingPrepared",
        "InstallMovedToBackup",
        "ReplacementCompleted",
        "RestoredFromBackup",
        "RestoreFailed",
        "ReplacementFailed",
        "ExternalRestoredFromBackup",
        "ExternalReplacementCompleted",
    };

    public void Validate(
        InstallPaths install,
        AppStatePaths appState,
        string? vaultRoot = null)
    {
        ArgumentNullException.ThrowIfNull(install);
        ArgumentNullException.ThrowIfNull(appState);
        if (OperationId == Guid.Empty)
            throw new FormatException("Update operation id is invalid.");
        if (!IsRecognizedStep(Step))
            throw new FormatException("Update recovery step is missing or unsupported.");
        if (UpdatedAtUtc == default)
            throw new FormatException("Update recovery timestamp is missing.");
        if (!UpdateManifestAuthority.IsLowerSha256(ManifestAuthoritySha256))
            throw new FormatException("Update recovery manifest authority digest is invalid.");

        install.EnsureDisjointFrom(appState, vaultRoot);

        var normalizedInstallRoot =
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(InstallRoot));
        if (!RootPathRules.AreSameRoot(normalizedInstallRoot, install.Root))
        {
            throw new FormatException(
                "Recovery InstallRoot does not match the approved deployment.");
        }

        var expectedPayloadRoot = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(
                Path.Combine(
                    appState.UpdateStagingPath,
                    OperationId.ToString("D"))));
        if (string.IsNullOrWhiteSpace(PayloadRoot)
            || !RootPathRules.AreSameRoot(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(PayloadRoot)),
                expectedPayloadRoot))
        {
            throw new FormatException(
                "Recovery payload root does not match the approved AppState operation staging directory.");
        }

        RootPathRules.RejectExistingReparsePoints(
            appState.Root,
            expectedPayloadRoot);

        if (Step is "AbortedParentStillRunning" or "DeferredShutdownDeadlineExpired")
        {
            if (!string.IsNullOrWhiteSpace(StagingRoot)
                || !string.IsNullOrWhiteSpace(BackupRoot))
            {
                ValidateDeterministicReplacementSiblings(
                    normalizedInstallRoot,
                    appState,
                    vaultRoot);
            }

            return;
        }

        ValidateDeterministicReplacementSiblings(
            normalizedInstallRoot,
            appState,
            vaultRoot);
    }

    private static bool IsRecognizedStep(string? step) =>
        !string.IsNullOrWhiteSpace(step)
        && (ExactSteps.Contains(step)
            || (step.StartsWith("Failed:", StringComparison.Ordinal)
                && step.Length > "Failed:".Length));

    private void ValidateDeterministicReplacementSiblings(
        string normalizedInstallRoot,
        AppStatePaths appState,
        string? vaultRoot)
    {
        var parentDirectory = Path.GetDirectoryName(normalizedInstallRoot);
        var installDirectoryName = Path.GetFileName(normalizedInstallRoot);
        if (string.IsNullOrWhiteSpace(parentDirectory)
            || string.IsNullOrWhiteSpace(installDirectoryName))
        {
            throw new FormatException(
                "Recovery InstallRoot cannot be a filesystem drive root.");
        }

        var expectedStagingRoot = Path.Combine(
            parentDirectory,
            $"{installDirectoryName}.staged.{OperationId:N}");
        var expectedBackupRoot = Path.Combine(
            parentDirectory,
            $"{installDirectoryName}.backup.{OperationId:N}");
        if (string.IsNullOrWhiteSpace(StagingRoot)
            || string.IsNullOrWhiteSpace(BackupRoot))
        {
            throw new FormatException(
                "Recovery replacement sibling paths are incomplete.");
        }

        var normalizedStagingRoot =
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(StagingRoot));
        var normalizedBackupRoot =
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(BackupRoot));
        if (!RootPathRules.AreSameRoot(
            normalizedStagingRoot,
            expectedStagingRoot))
        {
            throw new FormatException(
                "Recovery staging root does not match the operation's approved InstallRoot sibling.");
        }
        if (!RootPathRules.AreSameRoot(
            normalizedBackupRoot,
            expectedBackupRoot))
        {
            throw new FormatException(
                "Recovery backup root does not match the operation's approved InstallRoot sibling.");
        }

        RootPathRules.EnsureDisjoint(
            "StagingRoot",
            normalizedStagingRoot,
            "AppStateRoot",
            appState.Root);
        RootPathRules.EnsureDisjoint(
            "BackupRoot",
            normalizedBackupRoot,
            "AppStateRoot",
            appState.Root);
        if (!string.IsNullOrWhiteSpace(vaultRoot))
        {
            RootPathRules.EnsureDisjoint(
                "StagingRoot",
                normalizedStagingRoot,
                "VaultRoot",
                vaultRoot);
            RootPathRules.EnsureDisjoint(
                "BackupRoot",
                normalizedBackupRoot,
                "VaultRoot",
                vaultRoot);
        }
    }
}

public sealed class UpdateRecoveryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly AppStatePaths _appState;

    public UpdateRecoveryStore(AppStatePaths appState) =>
        _appState = appState ?? throw new ArgumentNullException(nameof(appState));

    public async Task SaveAsync(
        UpdateRecoveryPlan plan,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var path = GetRecoveryPlanPath(plan.OperationId);
        await UpdatePathGuard.WriteAtomicAsync(path,
            JsonSerializer.SerializeToUtf8Bytes(plan, JsonOptions), cancellationToken).ConfigureAwait(false);
    }

    public async Task<UpdateAuthorityReadResult<UpdateRecoveryPlan>> ReadAsync(
        Guid operationId,
        InstallPaths install,
        string? vaultRoot = null,
        CancellationToken cancellationToken = default)
    {
        if (operationId == Guid.Empty)
            throw new ArgumentException(
                "Update operation id is required.",
                nameof(operationId));
        ArgumentNullException.ThrowIfNull(install);

        var path = GetRecoveryPlanPath(operationId);
        try
        {
            if (!File.Exists(path))
                return UpdateAuthorityReadResult<UpdateRecoveryPlan>.Missing();

            await using var stream = File.OpenRead(path);
            var plan = await JsonSerializer
                .DeserializeAsync<UpdateRecoveryPlan>(
                    stream,
                    JsonOptions,
                    cancellationToken)
                .ConfigureAwait(false)
                ?? throw new FormatException("Update recovery plan is empty.");

            if (plan.OperationId != operationId)
            {
                throw new FormatException(
                    "Update recovery plan operation id does not match its operation directory.");
            }

            plan.Validate(install, _appState, vaultRoot);
            return UpdateAuthorityReadResult<UpdateRecoveryPlan>.Valid(plan);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is JsonException
            or NotSupportedException
            or FormatException
            or IOException
            or UnauthorizedAccessException
            or ArgumentException)
        {
            return UpdateAuthorityReadResult<UpdateRecoveryPlan>.Corrupt(
                $"Update recovery journal is corrupt or unreadable ({exception.GetType().Name}).");
        }
    }

    public async Task<UpdateRecoveryPlan?> LoadAsync(
        Guid operationId,
        InstallPaths install,
        string? vaultRoot = null,
        CancellationToken cancellationToken = default)
    {
        var read = await ReadAsync(
            operationId,
            install,
            vaultRoot,
            cancellationToken).ConfigureAwait(false);
        return read.Status switch
        {
            UpdateAuthorityReadStatus.Missing => null,
            UpdateAuthorityReadStatus.Valid => read.Value,
            UpdateAuthorityReadStatus.Corrupt => throw new FormatException(
                read.SafeError ?? "Update recovery journal is corrupt or unreadable."),
            _ => throw new InvalidOperationException("Unknown update recovery read status."),
        };
    }

    public async Task<UpdateAuthorityReadResult<UpdateHandoff>> ReadHandoffAsync(
        Guid operationId,
        CancellationToken cancellationToken = default,
        string? expectedHandoffSha256 = null,
        string? expectedManifestAuthoritySha256 = null)
    {
        if (operationId == Guid.Empty)
            throw new ArgumentException(
                "Update operation id is required.",
                nameof(operationId));

        var path = Path.Combine(
            _appState.GetUpdateToolsPath(operationId),
            "handoff.json");
        try
        {
            if (!File.Exists(path))
                return UpdateAuthorityReadResult<UpdateHandoff>.Missing();

            UpdatePathGuard.Resolve(path);
            await using var stream = File.OpenRead(path);
            if (expectedHandoffSha256 is not null)
            {
                var digest = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
                if (!string.Equals(digest, expectedHandoffSha256, StringComparison.Ordinal))
                    throw new FormatException("Handoff digest does not match approved evidence.");
                stream.Position = 0;
            }
            var handoff = await JsonSerializer
                .DeserializeAsync<UpdateHandoff>(
                    stream,
                    JsonOptions,
                    cancellationToken)
                .ConfigureAwait(false)
                ?? throw new FormatException("Update handoff is empty.");

            if (handoff.OperationId != operationId)
            {
                throw new FormatException(
                    "Update handoff operation id does not match its operation directory.");
            }
            if (handoff.Manifest is null)
                throw new FormatException("Update handoff manifest is missing.");
            if (string.IsNullOrWhiteSpace(handoff.SourcePayloadPath)
                || string.IsNullOrWhiteSpace(handoff.DestinationInstallRoot))
            {
                throw new FormatException(
                    "Update handoff runtime path authority is incomplete.");
            }

            handoff.Manifest.Validate();
            if (expectedManifestAuthoritySha256 is not null && !string.Equals(
                handoff.Manifest.ComputeAuthoritySha256(), expectedManifestAuthoritySha256, StringComparison.Ordinal))
                throw new FormatException("Manifest authority does not match approved evidence.");
            return UpdateAuthorityReadResult<UpdateHandoff>.Valid(handoff);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is JsonException
            or NotSupportedException
            or FormatException
            or IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NullReferenceException)
        {
            return UpdateAuthorityReadResult<UpdateHandoff>.Corrupt(
                $"Update handoff is corrupt or unreadable ({exception.GetType().Name}).");
        }
    }

    public async Task<UpdateHandoff?> LoadHandoffAsync(
        Guid operationId,
        CancellationToken cancellationToken = default)
    {
        var read = await ReadHandoffAsync(
            operationId,
            cancellationToken).ConfigureAwait(false);
        return read.Status switch
        {
            UpdateAuthorityReadStatus.Missing => null,
            UpdateAuthorityReadStatus.Valid => read.Value,
            UpdateAuthorityReadStatus.Corrupt => throw new FormatException(
                read.SafeError ?? "Update handoff is corrupt or unreadable."),
            _ => throw new InvalidOperationException("Unknown update handoff read status."),
        };
    }

    private string GetRecoveryPlanPath(Guid operationId) =>
        Path.Combine(
            _appState.GetUpdateToolsPath(operationId),
            "recovery-plan.json");
}
