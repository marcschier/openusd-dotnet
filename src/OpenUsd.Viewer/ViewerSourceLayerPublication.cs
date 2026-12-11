// Copyright (c) marcschier. Licensed under the MIT License.

using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace OpenUsd.Viewer;

internal sealed class ViewerSourceLayerPublication : IAsyncDisposable
{
    private readonly string _destination;
    private readonly string _name;
    private readonly string _stagingPath;
    private readonly Microsoft.Win32.SafeHandles.SafeFileHandle _parent;
    private readonly ViewerPhysicalFileIdentity _parentIdentity;
    private readonly FileStream _source;
    private readonly ViewerFileIdentity _sourceIdentity;
    private readonly string _backupPath;
    private readonly FileStream _backup;
    private readonly ViewerFileIdentity _backupIdentity;
    private ViewerPhysicalFileIdentity _stagingPhysicalIdentity;
    private FileStream? _staging;
    private ViewerFileIdentity? _stagingIdentity;
    private FileStream? _publishedGuard;
    private FileStream? _publishedBackupGuard;
    private bool _trustedStaging;
    private bool _published;
    private bool _stagingNoLongerNamed;
    private bool _rollbackFailed;
    private bool _disposed;

    private ViewerSourceLayerPublication(
        string destination,
        string stagingPath,
        Microsoft.Win32.SafeHandles.SafeFileHandle parent,
        ViewerPhysicalFileIdentity parentIdentity,
        FileStream source,
        ViewerFileIdentity sourceIdentity,
        string backupPath,
        FileStream backup,
        ViewerFileIdentity backupIdentity,
        ViewerPhysicalFileIdentity stagingPhysicalIdentity)
    {
        _destination = destination;
        _name = Path.GetFileName(destination);
        _stagingPath = stagingPath;
        _parent = parent;
        _parentIdentity = parentIdentity;
        _source = source;
        _sourceIdentity = sourceIdentity;
        _backupPath = backupPath;
        _backup = backup;
        _backupIdentity = backupIdentity;
        _stagingPhysicalIdentity = stagingPhysicalIdentity;
    }

    internal string StagingPath => _stagingPath;
    internal string BackupPath => _backupPath;
    internal bool RequiresReconciliation => _rollbackFailed;
    internal ViewerPhysicalFileIdentity TrustedStagingIdentity =>
        _stagingIdentity?.PhysicalIdentity ??
        throw new InvalidOperationException("A trusted source export is not retained.");

    internal static async Task<ViewerSourceLayerPublication> BeginAsync(
        string sourcePath,
        string expectedSourceFingerprint,
        CancellationToken cancellationToken,
        Action<string>? afterBackupOpened = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Guarded source-layer publication currently requires Windows.");
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedSourceFingerprint);
        cancellationToken.ThrowIfCancellationRequested();

        string destination = ViewerWindowsFiles.NormalizePath(sourcePath);
        string directory = Path.GetDirectoryName(destination) ??
            throw new ArgumentException("The source layer has no parent directory.", nameof(sourcePath));
        string name = Path.GetFileName(destination);
        if (name.Length is <= 0 or > 255)
        {
            throw new NotSupportedException("The source layer file name exceeds the publication bound.");
        }

        Microsoft.Win32.SafeHandles.SafeFileHandle parent =
            ViewerWindowsFiles.OpenDirectoryForPublication(directory);
        FileStream? source = null;
        FileStream? backup = null;
        string? backupPath = null;
        bool backupCreated = false;
        ViewerPhysicalFileIdentity backupPhysicalIdentity = default;
        string? stagingPath = null;
        ViewerPhysicalFileIdentity? stagingPhysicalIdentity = null;
        try
        {
            ViewerPhysicalFileIdentity parentIdentity = ViewerWindowsFiles.GetIdentity(parent);
            source = ViewerWindowsFiles.OpenReadForReplacement(destination, destination);
            ViewerFileIdentity sourceIdentity = await ReadIdentityAsync(
                source, destination, parentIdentity, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(sourceIdentity.Sha256, expectedSourceFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(
                    "The source layer changed after it was verified. Reopen the document before saving.");
            }

            string backupName = $".openusd-source-backup-{Guid.NewGuid():N}.tmp";
            backupPath = Path.Combine(directory, backupName);
            backupPhysicalIdentity = sourceIdentity.PhysicalIdentity ??
                throw new InvalidDataException("The source layer has no physical identity.");
            ViewerWindowsFiles.CreateHardLink(backupPath, destination);
            backupCreated = true;
            backup = ViewerWindowsFiles.OpenReadForReplacement(backupPath, backupPath);
            afterBackupOpened?.Invoke(backupPath);
            ViewerFileIdentity backupIdentity = await ReadIdentityAsync(
                backup, backupPath, parentIdentity, cancellationToken).ConfigureAwait(false);
            if (backupIdentity.PhysicalIdentity != sourceIdentity.PhysicalIdentity ||
                backupIdentity.Length != sourceIdentity.Length ||
                !string.Equals(backupIdentity.Sha256, sourceIdentity.Sha256, StringComparison.Ordinal))
            {
                throw new IOException("The source layer changed while its rollback link was created.");
            }

            string exportExtension = SelectExportExtension(destination, source);
            string stagingName = $".openusd-source-{Guid.NewGuid():N}{exportExtension}";
            ViewerPhysicalFileIdentity createdStagingIdentity;
            using (FileStream staging = ViewerWindowsFiles.CreateStaging(directory, stagingName))
            {
                createdStagingIdentity = ViewerWindowsFiles.GetIdentity(staging.SafeFileHandle);
            }
            stagingPath = Path.Combine(directory, stagingName);
            stagingPhysicalIdentity = createdStagingIdentity;
            return new ViewerSourceLayerPublication(
                destination, stagingPath, parent, parentIdentity, source, sourceIdentity,
                backupPath, backup, backupIdentity, createdStagingIdentity);
        }
        catch (Exception failure)
        {
            var cleanupFailures = new List<Exception>();
            try
            {
                if (backupCreated && backupPath is not null)
                {
                    CleanupFailedCaptureFile(backupPath, backupPhysicalIdentity, cleanupFailures);
                }
                if (stagingPath is not null && stagingPhysicalIdentity is { } stagingIdentity)
                {
                    CleanupFailedCaptureFile(stagingPath, stagingIdentity, cleanupFailures);
                }
            }
            finally
            {
                backup?.Dispose();
                source?.Dispose();
                parent.Dispose();
            }
            if (cleanupFailures.Count != 0)
            {
                cleanupFailures.Insert(0, failure);
                throw new IOException(
                    "The source-layer capture failed and its temporary files could not be safely cleaned. " +
                    "The reported paths were left untouched.",
                    new AggregateException(cleanupFailures));
            }
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CleanupFailedCaptureFile(
        string path, ViewerPhysicalFileIdentity identity, List<Exception> failures)
    {
        try
        {
            ViewerWindowsFiles.DeleteOwnedPublicationFile(path, path, identity);
        }
        catch (Exception failure) when (
            failure is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            failures.Add(new IOException($"The temporary path '{path}' could not be safely removed.", failure));
        }
    }

    internal async Task CompleteStagingAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Guarded source-layer publication currently requires Windows.");
        }
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_stagingIdentity is not null)
        {
            throw new InvalidOperationException("The source layer was already staged.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        FileStream staging = ViewerWindowsFiles.OpenReadForReplacement(_stagingPath, _stagingPath);
        try
        {
            ViewerFileIdentity identity = await ReadIdentityAsync(
                staging, _stagingPath, _parentIdentity, cancellationToken).ConfigureAwait(false);
            ViewerPhysicalFileIdentity physicalIdentity = identity.PhysicalIdentity ??
                throw new InvalidDataException("The staged source layer has no physical identity.");
            if (identity.Length <= 0 ||
                physicalIdentity == _sourceIdentity.PhysicalIdentity)
            {
                throw new InvalidDataException("The staged source layer is empty or aliases its destination.");
            }
            _stagingPhysicalIdentity = physicalIdentity;
            _staging = staging;
            _stagingIdentity = identity;
        }
        catch
        {
            staging.Dispose();
            throw;
        }
    }

    internal async Task WriteStagingAsync(
        ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Guarded source-layer publication currently requires Windows.");
        }
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_stagingIdentity is not null)
        {
            throw new InvalidOperationException("The source layer was already staged.");
        }
        if (bytes.Length <= 0 || bytes.Length > ViewerFileIdentity.MaximumSourceFileBytes)
        {
            throw new InvalidDataException("The serialized source layer is outside the 16 MiB identity bound.");
        }
        if (!Path.GetExtension(_stagingPath).Equals(".usda", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                "Trusted source publication currently supports USDA text output only.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        FileStream staging = ViewerWindowsFiles.OpenOwnedStagingForWrite(
            _stagingPath, _stagingPhysicalIdentity);
        try
        {
            staging.SetLength(0);
            await staging.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            staging.Flush(flushToDisk: true);
            ViewerFileIdentity identity = await ReadIdentityAsync(
                staging, _stagingPath, _parentIdentity, cancellationToken).ConfigureAwait(false);
            ViewerPhysicalFileIdentity physicalIdentity = identity.PhysicalIdentity ??
                throw new InvalidDataException("The staged source layer has no physical identity.");
            if (physicalIdentity != _stagingPhysicalIdentity ||
                identity.Length != bytes.Length)
            {
                throw new IOException("The owned staging file changed while source bytes were written.");
            }
            _staging = staging;
            _stagingIdentity = identity;
            _trustedStaging = true;
        }
        catch
        {
            staging.Dispose();
            throw;
        }
    }

    internal async Task VerifyStagingAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Guarded source-layer publication currently requires Windows.");
        }
        ObjectDisposedException.ThrowIf(_disposed, this);
        ViewerFileIdentity expected = _stagingIdentity ??
            throw new InvalidOperationException("The exported source layer has not been validated.");
        cancellationToken.ThrowIfCancellationRequested();
        if (_trustedStaging)
        {
            FileStream trusted = _staging ??
                throw new InvalidOperationException("The trusted source export has no retained file handle.");
            ViewerFileIdentity actual = await ReadIdentityAsync(
                trusted, _stagingPath, _parentIdentity, cancellationToken).ConfigureAwait(false);
            if (!expected.Matches(actual))
            {
                throw new IOException("The trusted source export changed before publication.");
            }
            return;
        }
        FileStream staging = ViewerWindowsFiles.OpenReadForReplacement(_stagingPath, _stagingPath);
        try
        {
            ViewerFileIdentity actual = await ReadIdentityAsync(
                staging, _stagingPath, _parentIdentity, cancellationToken).ConfigureAwait(false);
            if (!expected.Matches(actual))
            {
                throw new IOException("The source export was replaced after capture. No source bytes were published.");
            }
        }
        finally
        {
            staging.Dispose();
        }
    }

    internal async Task<byte[]> ReadTrustedStagingAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_trustedStaging || _staging is not { } trusted)
        {
            throw new InvalidOperationException("A trusted resident source export is not retained.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        trusted.Position = 0;
        if (trusted.Length is <= 0 or > ViewerFileIdentity.MaximumSourceFileBytes)
        {
            throw new InvalidDataException("The trusted staged source is outside the 16 MiB identity bound.");
        }
        byte[] bytes = GC.AllocateUninitializedArray<byte>(checked((int)trusted.Length));
        await trusted.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        return bytes;
    }

    internal ViewerFileIdentity Publish(
        bool protectPublished = false,
        Action? afterValidation = null,
        Action? afterCommitBeforeProtection = null,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Guarded source-layer publication currently requires Windows.");
        }
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_published)
        {
            throw new InvalidOperationException("The source layer was already published.");
        }
        ViewerFileIdentity expected = _stagingIdentity ??
            throw new InvalidOperationException("The exported source layer has not been validated.");

        cancellationToken.ThrowIfCancellationRequested();
        _source.Dispose();
        _backup.Dispose();
        _staging?.Dispose();
        _staging = null;
        using Microsoft.Win32.SafeHandles.SafeFileHandle transaction =
            ViewerWindowsFiles.CreatePublicationTransaction();
        using FileStream source = ViewerWindowsFiles.OpenTransactedForPublication(
            _destination, _destination, transaction, forRename: false);
        using FileStream backup = ViewerWindowsFiles.OpenTransactedForPublication(
            _backupPath, _backupPath, transaction, forRename: false);
        using FileStream staging = ViewerWindowsFiles.OpenTransactedForPublication(
            _stagingPath, _stagingPath, transaction, forRename: true);
        if (!_sourceIdentity.Matches(ReadIdentity(source, _destination, _parentIdentity)) ||
            !_backupIdentity.Matches(ReadIdentity(backup, _backupPath, _parentIdentity)) ||
            !expected.Matches(ReadIdentity(staging, _stagingPath, _parentIdentity)))
        {
            throw new IOException("The source layer changed before publication. No source bytes were replaced.");
        }
        afterValidation?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        ViewerWindowsFiles.RenameReplacingOpenTarget(staging.SafeFileHandle, _parent, _name);
        ViewerFileIdentity published = expected with { FullPath = _destination };
        if (protectPublished)
        {
            // A read-only transaction handle can overlap the ordinary guard after commit.
            staging.Dispose();
        }
        using FileStream? handoff = protectPublished
            ? ViewerWindowsFiles.OpenTransactedReadGuard(_destination, _destination, transaction)
            : null;
        if (handoff is not null &&
            !published.Matches(ReadIdentity(handoff, _destination, _parentIdentity)))
        {
            throw new IOException("The staged source changed inside the publication transaction.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            ViewerWindowsFiles.CommitPublicationTransaction(transaction);
        }
        catch (IOException failure)
        {
            _rollbackFailed = true;
            throw new IOException(
                "The source publication could not be confirmed. " +
                $"The prior source backup is retained at '{_backupPath}'.",
                failure);
        }
        _published = true;
        _stagingNoLongerNamed = true;
        if (protectPublished)
        {
            try
            {
                afterCommitBeforeProtection?.Invoke();
                RetainDestination(published);
                RetainBackup();
            }
            catch (IOException failure)
            {
                _rollbackFailed = true;
                throw new IOException(
                    $"The staged source was published, but its file could not be retained for acknowledgement. " +
                    $"The prior source backup is retained at '{_backupPath}'.",
                    failure);
            }
            catch
            {
                _rollbackFailed = true;
                throw;
            }
        }
        return published;
    }

    internal void Rollback(
        bool protectRestored = false,
        Action? afterValidation = null,
        Action? afterCommitBeforeProtection = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Guarded source-layer publication currently requires Windows.");
        }
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_published)
        {
            return;
        }
        ReleasePublishedGuard();
        try
        {
            ViewerFileIdentity staged = _stagingIdentity ??
                throw new InvalidDataException("The published source has no observed identity.");
            ViewerFileIdentity published = staged with { FullPath = _destination };
            string directory = Path.GetDirectoryName(_backupPath) ??
                throw new InvalidDataException("The rollback link has no parent directory.");
            string recoveryPath = Path.Combine(directory, $".openusd-source-rollback-{Guid.NewGuid():N}.tmp");
            using Microsoft.Win32.SafeHandles.SafeFileHandle transaction =
                ViewerWindowsFiles.CreatePublicationTransaction();
            using FileStream source = ViewerWindowsFiles.OpenTransactedForPublication(
                _destination, _destination, transaction, forRename: false);
            using FileStream backup = ViewerWindowsFiles.OpenTransactedForPublication(
                _backupPath, _backupPath, transaction, forRename: false);
            if (!published.Matches(ReadIdentity(source, _destination, _parentIdentity)) ||
                !_backupIdentity.Matches(ReadIdentity(backup, _backupPath, _parentIdentity)))
            {
                throw new IOException("The published source or its backup changed before rollback.");
            }
            ViewerWindowsFiles.CreateTransactedHardLink(recoveryPath, _backupPath, transaction);
            using FileStream recovery = ViewerWindowsFiles.OpenTransactedForPublication(
                recoveryPath, recoveryPath, transaction, forRename: true);
            ViewerFileIdentity expectedRecovery = _backupIdentity with { FullPath = recoveryPath };
            if (!expectedRecovery.Matches(ReadIdentity(recovery, recoveryPath, _parentIdentity)))
            {
                throw new IOException("The source recovery link changed before rollback.");
            }
            afterValidation?.Invoke();
            ViewerWindowsFiles.RenameReplacingOpenTarget(recovery.SafeFileHandle, _parent, _name);
            ViewerFileIdentity restored = _backupIdentity with { FullPath = _destination };
            if (protectRestored)
            {
                recovery.Dispose();
            }
            using FileStream? handoff = protectRestored
                ? ViewerWindowsFiles.OpenTransactedReadGuard(_destination, _destination, transaction)
                : null;
            if (handoff is not null &&
                !restored.Matches(ReadIdentity(handoff, _destination, _parentIdentity)))
            {
                throw new IOException("The source recovery link changed inside the transaction.");
            }
            ViewerWindowsFiles.CommitPublicationTransaction(transaction);
            _published = false;
            if (protectRestored)
            {
                afterCommitBeforeProtection?.Invoke();
                RetainDestination(restored);
            }
        }
        catch
        {
            _rollbackFailed = true;
            throw;
        }
    }

    internal void ReleasePublishedGuard()
    {
        _publishedGuard?.Dispose();
        _publishedGuard = null;
        _publishedBackupGuard?.Dispose();
        _publishedBackupGuard = null;
    }

    public ValueTask DisposeAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Guarded source-layer publication currently requires Windows.");
        }
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }
        _disposed = true;
        try
        {
            ReleasePublishedGuard();
            _staging?.Dispose();
            _staging = null;
            if (!_stagingNoLongerNamed)
            {
                ViewerWindowsFiles.DeleteOwnedPublicationFile(
                    _stagingPath, _stagingPath, _stagingPhysicalIdentity);
            }
            if (!_rollbackFailed)
            {
                ViewerWindowsFiles.DeleteOwnedPublicationFile(
                    _backupPath, _backupPath, _backupIdentity.PhysicalIdentity ??
                        throw new InvalidDataException("The rollback link has no physical identity."));
            }
        }
        finally
        {
            _staging?.Dispose();
            _backup.Dispose();
            _source.Dispose();
            _parent.Dispose();
        }
        return ValueTask.CompletedTask;
    }

    [SupportedOSPlatform("windows")]
    private void RetainDestination(ViewerFileIdentity expected)
    {
        FileStream guard = ViewerWindowsFiles.OpenRead(_destination, _destination);
        try
        {
            if (!expected.Matches(ReadIdentity(guard, _destination, _parentIdentity)))
            {
                throw new IOException("The source layer changed after the transaction committed.");
            }
            _publishedGuard = guard;
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private void RetainBackup()
    {
        FileStream guard = ViewerWindowsFiles.OpenRead(_backupPath, _backupPath);
        try
        {
            if (!_backupIdentity.Matches(ReadIdentity(guard, _backupPath, _parentIdentity)))
            {
                throw new IOException("The rollback backup changed after the transaction committed.");
            }
            _publishedBackupGuard = guard;
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    private static async Task<ViewerFileIdentity> ReadIdentityAsync(
        FileStream stream,
        string path,
        ViewerPhysicalFileIdentity parentIdentity,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Guarded source-layer publication currently requires Windows.");
        }
        stream.Position = 0;
        long length = stream.Length;
        if (length > ViewerFileIdentity.MaximumSourceFileBytes)
        {
            throw new InvalidDataException("A source layer exceeds the 16 MiB identity read limit.");
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            int requested = (int)Math.Max(1, Math.Min(
                buffer.Length, ViewerFileIdentity.MaximumSourceFileBytes - total));
            int read = await stream.ReadAsync(buffer.AsMemory(0, requested), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            if (read > ViewerFileIdentity.MaximumSourceFileBytes - total)
            {
                throw new InvalidDataException("A source layer grew beyond the 16 MiB identity read limit.");
            }
            total += read;
            hash.AppendData(buffer, 0, read);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (total != length || stream.Length != length)
        {
            throw new IOException("A source layer changed while its file identity was captured.");
        }
        return new ViewerFileIdentity(
            path, true, total, Convert.ToHexString(hash.GetHashAndReset()),
            ViewerWindowsFiles.GetIdentity(stream.SafeFileHandle), parentIdentity);
    }

    private static ViewerFileIdentity ReadIdentity(
        FileStream stream, string path, ViewerPhysicalFileIdentity parentIdentity)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Guarded source-layer publication currently requires Windows.");
        }
        stream.Position = 0;
        long length = stream.Length;
        if (length > ViewerFileIdentity.MaximumSourceFileBytes)
        {
            throw new InvalidDataException("A source layer exceeds the 16 MiB identity read limit.");
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            int requested = (int)Math.Max(1, Math.Min(
                buffer.Length, ViewerFileIdentity.MaximumSourceFileBytes - total));
            int read = stream.Read(buffer, 0, requested);
            if (read == 0)
            {
                break;
            }
            if (read > ViewerFileIdentity.MaximumSourceFileBytes - total)
            {
                throw new InvalidDataException("A source layer grew beyond the 16 MiB identity read limit.");
            }
            total += read;
            hash.AppendData(buffer, 0, read);
        }
        if (total != length || stream.Length != length)
        {
            throw new IOException("A source layer changed while its file identity was captured.");
        }
        return new ViewerFileIdentity(
            path, true, total, Convert.ToHexString(hash.GetHashAndReset()),
            ViewerWindowsFiles.GetIdentity(stream.SafeFileHandle), parentIdentity);
    }

    private static string SelectExportExtension(string sourcePath, FileStream source)
    {
        string extension = Path.GetExtension(sourcePath);
        if (extension.Equals(".usda", StringComparison.OrdinalIgnoreCase))
        {
            return ".usda";
        }
        if (extension.Equals(".usdc", StringComparison.OrdinalIgnoreCase))
        {
            return ".usdc";
        }
        if (!extension.Equals(".usd", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException("Source publication supports .usd, .usda, and .usdc layers only.");
        }

        source.Position = 0;
        Span<byte> header = stackalloc byte[8];
        int read = source.Read(header);
        source.Position = 0;
        if (read >= 5 && header[..5].SequenceEqual("#usda"u8))
        {
            return ".usda";
        }
        if (read == 8 && header.SequenceEqual("PXR-USDC"u8))
        {
            return ".usdc";
        }
        throw new NotSupportedException(
            "The .usd source format could not be identified without changing its encoding.");
    }

}
