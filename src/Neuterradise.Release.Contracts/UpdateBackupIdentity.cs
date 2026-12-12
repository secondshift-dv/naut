using System.Security.Cryptography;
using System.Text;

namespace Neuterradise.Release.Contracts;

/// <summary>Operation-bound inventory of the exact pre-replacement install tree.
/// Recovery never infers backup identity from the sibling directory name alone.</summary>
public static class UpdateBackupIdentity
{
    public static string Compute(string root, CancellationToken cancellationToken = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Record(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }
        void Visit(string directory)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetRelativePath(root, entry).Replace('\\', '/');
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Backup inventory contains a reparse entry.");
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    using var child = UpdatePathGuard.PinChildDirectory(entry);
                    Record("D"); Record(name); Visit(entry);
                }
                else
                {
                    using var stream = UpdatePathGuard.OpenReadFile(entry);
                    Record("F"); Record(name); Record(stream.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    hash.AppendData(SHA256.HashData(stream));
                }
            }
        }
        // Root ancestors remain pinned throughout traversal. Each recursive call pins its
        // immediate child; regular-file opens independently reject reparse entries.
        using var pins = UpdatePathGuard.PinDirectory(root);
        Visit(root);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    // Call under the operation lease before catalog writes, with validated disjoint roots.
    // An occupied target may be moved only with its operation-bound directory identity.
    public static void RestoreVerified(string operationDir, string installRoot, string stagingRoot,
        string backupRoot, string handoffSha256, string? replacementDirectoryIdentity = null)
    {
        if (!Matches(operationDir, backupRoot, handoffSha256, CancellationToken.None))
            throw new IOException("Rollback backup identity could not be verified.");
        if (Path.Exists(installRoot))
        {
            if (replacementDirectoryIdentity is null || Path.Exists(stagingRoot))
                throw new IOException("Rollback destination is ambiguous; recovery evidence retained.");
            UpdatePathGuard.MoveSibling(installRoot, stagingRoot, replacementDirectoryIdentity);
        }
        UpdatePathGuard.MoveSibling(backupRoot, installRoot);
        if (!Matches(operationDir, installRoot, handoffSha256, CancellationToken.None))
            throw new IOException("Restored install does not match the approved original.");
    }

    public static void RecordBeforeMove(string operationDir, string installRoot, string handoffSha256,
        CancellationToken cancellationToken)
    {
        using var pins = UpdatePathGuard.PinDirectory(operationDir);
        var digest = Compute(installRoot, cancellationToken);
        using var stream = new FileStream(Path.Combine(operationDir, "backup.identity"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        stream.Write(Encoding.ASCII.GetBytes(handoffSha256 + "\n" + digest));
        stream.Flush(flushToDisk: true);
    }

    public static bool Matches(string operationDir, string root, string handoffSha256,
        CancellationToken cancellationToken)
    {
        var identityPath = Path.Combine(operationDir, "backup.identity");
        using var pins = UpdatePathGuard.PinDirectory(operationDir);
        if (!File.Exists(identityPath)) return false;
        using var stream = UpdatePathGuard.OpenReadFile(identityPath);
        if (stream.Length != 129) return false;
        using var reader = new StreamReader(stream, Encoding.ASCII);
        return string.Equals(reader.ReadToEnd(), handoffSha256 + "\n" + Compute(root, cancellationToken),
            StringComparison.Ordinal);
    }
}
