using System.Text.Json;

namespace Neuterradise.Release.Contracts;

/// <summary>Bounded, operation-scoped failure evidence only; never grants recovery authority.</summary>
public static class UpdateFailureDiagnostic
{
    private const string FileName = "helper-failure.json";
    private const int MaximumBytes = 16 * 1024;

    private sealed record Evidence(Guid OperationId, string HandoffSha256, string ManifestSha256, string Detail);

    public static bool TryWrite(string operationDir, Guid operationId, string handoffSha256,
        string manifestSha256, string detail)
    {
        try
        {
            using var pins = UpdatePathGuard.PinDirectory(operationDir);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Evidence(operationId, handoffSha256,
                manifestSha256, detail[..Math.Min(detail.Length, 1024)]));
            // A failed helper may not own the lease. Create-new evidence cannot replace
            // the winning helper's journal or mutate its recovery state.
            using var stream = new FileStream(Path.Combine(operationDir, FileName),
                FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public static string? TryRead(string operationDir, Guid operationId, string? handoffSha256, string? manifestSha256)
    {
        if (handoffSha256 is null || manifestSha256 is null) return null;
        try
        {
            using var pins = UpdatePathGuard.PinDirectory(operationDir);
            using var stream = UpdatePathGuard.OpenReadFile(Path.Combine(operationDir, FileName));
            if (stream.Length > MaximumBytes) return null;
            var evidence = JsonSerializer.Deserialize<Evidence>(stream);
            return evidence is not null && evidence.OperationId == operationId
                && evidence.HandoffSha256 == handoffSha256 && evidence.ManifestSha256 == manifestSha256
                && !string.IsNullOrWhiteSpace(evidence.Detail) && evidence.Detail.Length <= 1024
                ? evidence.Detail : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            return null;
        }
    }
}
