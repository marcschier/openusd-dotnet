// Copyright (c) marcschier. Licensed under the MIT License.

using System.Runtime.Versioning;
using OpenUsd.Editing;
using OpenUsd.Interop;

namespace OpenUsd.Viewer.Tests;

[SupportedOSPlatform("windows")]
public sealed class ViewerSourceLayerPersistenceTests
{
    [Test]
    public async Task SetSourceEditOptIn_IsRequiredAndScopedToTheCurrentDocument()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        string secondRoot = Path.Combine(files.Root, "second-document");
        Directory.CreateDirectory(secondRoot);
        string secondSource = Path.Combine(secondRoot, "source.usda");
        await File.WriteAllTextAsync(secondSource, ViewerPortableReviewFixture.SourceText);
        await File.WriteAllTextAsync(
            Path.Combine(secondRoot, "sublayer.usda"), ViewerPortableReviewFixture.SublayerText);
        await File.WriteAllBytesAsync(
            Path.Combine(secondRoot, "texture.png"), ViewerPortableReviewFixture.AssetBytes);

        await using UsdStageScheduler firstScheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        await using UsdStageScheduler secondScheduler = UsdStageScheduler.OpenForReview(secondSource);
        UsdReviewSourceBinding firstBinding = await firstScheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        UsdReviewSourceBinding secondBinding = await secondScheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var first = new ViewerAuthoredEditController(firstScheduler, firstBinding);
        await using var second = new ViewerAuthoredEditController(secondScheduler, secondBinding);
        await MarkSourceDirtyAsync(firstScheduler, "first document edit");
        await MarkSourceDirtyAsync(secondScheduler, "second document edit");

        await Assert.That(first.SourceEditOptIn).IsFalse();
        await Assert.That(second.SourceEditOptIn).IsFalse();
        await Assert.That(async () => await first.PrepareSourceLayerSaveAsync())
            .Throws<InvalidOperationException>();
        await first.SetSourceEditOptInAsync(true);

        await Assert.That(first.SourceEditOptIn).IsTrue();
        await Assert.That(second.SourceEditOptIn).IsFalse();
        await Assert.That(async () => await second.PrepareSourceLayerSaveAsync())
            .Throws<InvalidOperationException>();
        await Assert.That((await File.ReadAllBytesAsync(files.SourcePath))
            .SequenceEqual(System.Text.Encoding.UTF8.GetBytes(ViewerPortableReviewFixture.SourceText))).IsTrue();
        await Assert.That((await File.ReadAllBytesAsync(secondSource))
            .SequenceEqual(System.Text.Encoding.UTF8.GetBytes(ViewerPortableReviewFixture.SourceText))).IsTrue();
    }

    [Test]
    public async Task PublishSourceLayerSave_RejectsCaptureAfterSourceOptInIsRevoked()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "edit after opting in");
        byte[] sourceBefore = await File.ReadAllBytesAsync(files.SourcePath);
        await using ViewerSourceLayerSaveCapture capture = await editor.PrepareSourceLayerSaveAsync();
        await editor.SetSourceEditOptInAsync(false);

        InvalidOperationException? error = await Assert.That(async () =>
            await editor.PublishSourceLayerSaveAsync(capture)).Throws<InvalidOperationException>();
        await Assert.That(error!.Message).Contains("explicit source-edit opt-in");
        await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(sourceBefore)).IsTrue();
        await Assert.That((await editor.ReadDocumentAsync()).State.Source.HasChanges).IsTrue();
    }

    [Test]
    public async Task PublishSourceLayerSave_RejectsCaptureOwnedByAnotherDocument()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        await editor.SetSourceEditOptInAsync(true);
        string rootIdentifier = await scheduler.InvokeAsync(static stage => stage.RootLayerIdentifier);
        UsdLayerEditingState rootState = await scheduler.InvokeAsync(stage =>
        {
            using UsdLayer root = stage.GetRootLayer();
            return root.GetEditingState();
        });
        ViewerSourceLayerPublication publication = await ViewerSourceLayerPublication.BeginAsync(
            files.SourcePath, binding.SourceFingerprint, CancellationToken.None);
        await using var foreignCapture = new ViewerSourceLayerSaveCapture(
            Guid.NewGuid(), rootIdentifier, rootState.Identity, rootState.Revision,
            files.SourcePath, binding, publication);
        byte[] sourceBefore = await File.ReadAllBytesAsync(files.SourcePath);

        await Assert.That(async () => await editor.PublishSourceLayerSaveAsync(foreignCapture))
            .Throws<InvalidOperationException>();

        await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(sourceBefore)).IsTrue();
        await Assert.That(File.Exists(publication.StagingPath)).IsTrue();
    }

    [Test]
    public async Task PublishSourceLayerSave_RejectsCaptureBoundToAnotherSource()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        string secondRoot = Path.Combine(files.Root, "second-source");
        Directory.CreateDirectory(secondRoot);
        string secondSource = Path.Combine(secondRoot, "source.usda");
        await File.WriteAllTextAsync(secondSource, ViewerPortableReviewFixture.SourceText);
        await File.WriteAllTextAsync(
            Path.Combine(secondRoot, "sublayer.usda"), ViewerPortableReviewFixture.SublayerText);
        await File.WriteAllBytesAsync(
            Path.Combine(secondRoot, "texture.png"), ViewerPortableReviewFixture.AssetBytes);
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        await using UsdStageScheduler foreignScheduler = UsdStageScheduler.OpenForReview(secondSource);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        UsdReviewSourceBinding foreignBinding = await foreignScheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "binding must match");
        byte[] sourceBefore = await File.ReadAllBytesAsync(files.SourcePath);
        await using ViewerSourceLayerSaveCapture valid = await editor.PrepareSourceLayerSaveAsync();
        ViewerSourceLayerSaveCapture foreign =
            valid with { SourceBinding = foreignBinding };

        await Assert.That(async () => await editor.PublishSourceLayerSaveAsync(foreign))
            .Throws<InvalidOperationException>();

        await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(sourceBefore)).IsTrue();
        await Assert.That(File.Exists(valid.Publication.StagingPath)).IsTrue();
    }

    [Test]
    public async Task PublishSourceLayerSave_RejectsCaptureForNonRootLayerWithoutPublishingBytes()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "root only");
        byte[] sourceBefore = await File.ReadAllBytesAsync(files.SourcePath);
        await using ViewerSourceLayerSaveCapture valid = await editor.PrepareSourceLayerSaveAsync();
        ViewerSourceLayerSaveCapture nonRoot = valid with { LayerIdentifier = "review-layer" };
        ViewerSourceLayerSaveCapture staleRoot = valid with { LayerIdentity = default };

        await Assert.That(async () => await editor.PublishSourceLayerSaveAsync(nonRoot))
            .Throws<IOException>();
        await Assert.That(async () => await editor.PublishSourceLayerSaveAsync(staleRoot))
            .Throws<IOException>();

        await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(sourceBefore)).IsTrue();
        await Assert.That(File.Exists(valid.Publication.StagingPath)).IsTrue();
    }

    [Test]
    public async Task PrepareSourceLayerSave_RequiresOptInAndCancellationLeavesNoPartialOutput()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        await MarkSourceDirtyAsync(scheduler, "cancelled edit");
        byte[] original = await File.ReadAllBytesAsync(files.SourcePath);

        await Assert.That(async () => await editor.PrepareSourceLayerSaveAsync())
            .Throws<InvalidOperationException>();
        await editor.SetSourceEditOptInAsync(true);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.That(async () => await editor.PrepareSourceLayerSaveAsync(cancellationToken: cancellation.Token))
            .Throws<OperationCanceledException>();

        await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(original)).IsTrue();
        await Assert.That(Directory.GetFiles(files.Root, ".openusd-source-*")).IsEmpty();
    }

    [Test]
    public async Task PrepareSourceLayerSave_PreventsSubstitutedExportFromBeingPublished()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "resident edit");
        byte[] original = await File.ReadAllBytesAsync(files.SourcePath);
        byte[] external = "#usda 1.0\n# substituted export\n"u8.ToArray();
        string? stagingPath = null;
        string? backupPath = null;
        bool substituted = false;
        bool foreignImagePublished = false;
        IOException? replacementFailure = null;
        ViewerSourceLayerSaveCapture? accepted = null;
        Exception? failure = null;

        try
        {
            accepted = await editor.PrepareSourceLayerSaveAsync(afterExport: publication =>
            {
                stagingPath = publication.StagingPath;
                backupPath = publication.BackupPath;
                try
                {
                    ViewerSourceLayerPublicationTests.ReplaceFileByHandle(stagingPath, external);
                    substituted = true;
                }
                catch (IOException error)
                {
                    replacementFailure = error;
                }
            });
            if (substituted)
            {
                await editor.PublishSourceLayerSaveAsync(accepted, afterPublication: () =>
                    foreignImagePublished = File.ReadAllBytes(files.SourcePath).SequenceEqual(external));
            }
        }
        catch (Exception error) when (
            error is IOException or InvalidDataException or InvalidOperationException or OpenUsdNativeException)
        {
            failure = error;
        }
        finally
        {
            if (accepted is not null)
            {
                await accepted.DisposeAsync();
            }
        }

        await Assert.That(stagingPath).IsNotNull();
        await Assert.That(backupPath).IsNotNull();
        await Assert.That(foreignImagePublished).IsFalse();
        if (substituted)
        {
            await Assert.That(accepted).IsNull();
            await Assert.That(failure).IsNotNull();
            await Assert.That((await File.ReadAllBytesAsync(stagingPath!)).SequenceEqual(external)).IsTrue();
            await Assert.That((await File.ReadAllBytesAsync(backupPath!)).SequenceEqual(original)).IsTrue();
        }
        else
        {
            await Assert.That(replacementFailure).IsNotNull();
            await Assert.That(accepted).IsNotNull();
            await Assert.That(failure).IsNull();
        }
        await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(original)).IsTrue();
        await Assert.That((await editor.ReadDocumentAsync()).State.Source.HasChanges).IsTrue();
        string residentComment = await scheduler.InvokeAsync(stage =>
        {
            using UsdLayer root = stage.GetRootLayer();
            return root.GetMetadataString("comment");
        });
        await Assert.That(residentComment).IsEqualTo("resident edit");
    }

    [Test]
    public async Task PrepareSourceLayerSave_CancellationAndCleanupConflictBothRemainObservable()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "cancelled resident edit");
        byte[] original = await File.ReadAllBytesAsync(files.SourcePath);
        using var cancellation = new CancellationTokenSource();
        string? stagingPath = null;
        string? backupPath = null;
        FileStream? backupGuard = null;
        ViewerSourceLayerSaveCapture? accepted = null;
        Exception? failure = null;

        try
        {
            try
            {
                accepted = await editor.PrepareSourceLayerSaveAsync(afterExport: publication =>
                {
                    stagingPath = publication.StagingPath;
                    backupPath = publication.BackupPath;
                    backupGuard = ViewerWindowsFiles.OpenRead(backupPath, backupPath);
                    cancellation.Cancel();
                }, cancellationToken: cancellation.Token);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException)
            {
                failure = error;
            }
            finally
            {
                if (accepted is not null)
                {
                    await accepted.DisposeAsync();
                }
            }

            await Assert.That(accepted).IsNull();
            await Assert.That(stagingPath).IsNotNull();
            await Assert.That(backupPath).IsNotNull();
            await Assert.That(backupGuard).IsNotNull();
            await Assert.That(() =>
            {
                using FileStream ignored = ViewerWindowsFiles.OpenForReplacementOperation(backupPath!, backupPath!);
            }).Throws<IOException>();
            await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(original)).IsTrue();
            await Assert.That((await File.ReadAllBytesAsync(backupPath!)).SequenceEqual(original)).IsTrue();
            await Assert.That((await editor.ReadDocumentAsync()).State.Source.HasChanges).IsTrue();
            await Assert.That(failure is IOException { InnerException: AggregateException }).IsTrue();
            var failures = (AggregateException)failure!.InnerException!;
            await Assert.That(failures.InnerExceptions.Any(static error => error is OperationCanceledException))
                .IsTrue();
            await Assert.That(failures.InnerExceptions.Any(static error => error is IOException)).IsTrue();
            string residentComment = await scheduler.InvokeAsync(stage =>
            {
                using UsdLayer root = stage.GetRootLayer();
                return root.GetMetadataString("comment");
            });
            await Assert.That(residentComment).IsEqualTo("cancelled resident edit");
        }
        finally
        {
            backupGuard?.Dispose();
        }
    }

    [Test]
    public async Task PublishSourceLayerSave_RejectsChangedLayerRevisionWithoutPublishingBytes()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "captured edit");
        byte[] original = await File.ReadAllBytesAsync(files.SourcePath);
        await using ViewerSourceLayerSaveCapture capture = await editor.PrepareSourceLayerSaveAsync();
        await MarkSourceDirtyAsync(scheduler, "revision changed after capture");

        await Assert.That(async () => await editor.PublishSourceLayerSaveAsync(capture))
            .Throws<IOException>();

        await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(original)).IsTrue();
        await Assert.That(File.Exists(capture.Publication.StagingPath)).IsTrue();
    }

    [Test]
    public async Task PrepareSourceLayerSave_RejectsStaleVerifiedSourceFingerprintWithoutOverwrite()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "stale fingerprint");
        byte[] external = "#usda 1.0\n# changed after source verification\n"u8.ToArray();
        ViewerSourceLayerPublicationTests.ReplaceFileByHandle(files.SourcePath, external);

        await Assert.That(async () => await editor.PrepareSourceLayerSaveAsync()).Throws<IOException>();

        await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(external)).IsTrue();
        await Assert.That(Directory.GetFiles(files.Root, ".openusd-source-*")).IsEmpty();
    }

    [Test]
    public async Task PublishSourceLayerSave_RefusesExternalConflictAndFreshCaptureCanRetry()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "retry edit");
        byte[] original = await File.ReadAllBytesAsync(files.SourcePath);
        await using ViewerSourceLayerSaveCapture stale = await editor.PrepareSourceLayerSaveAsync();
        byte[] external = "#usda 1.0\n# external writer wins\n"u8.ToArray();
        ViewerSourceLayerPublicationTests.ReplaceFileByHandle(files.SourcePath, external);

        await Assert.That(async () => await editor.PublishSourceLayerSaveAsync(stale)).Throws<IOException>();
        await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(external)).IsTrue();
        await stale.DisposeAsync();

        ViewerSourceLayerPublicationTests.ReplaceFileByHandle(files.SourcePath, original);
        await using ViewerSourceLayerSaveCapture retry = await editor.PrepareSourceLayerSaveAsync();
        ViewerSourceLayerSaveResult result = await editor.PublishSourceLayerSaveAsync(retry);

        await Assert.That(result.Message).Contains("Source layer saved");
        await Assert.That(result.ReviewBindingRefreshed).IsTrue();
        await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(original)).IsFalse();
        string publishedComment = await scheduler.InvokeAsync(stage =>
        {
            using UsdLayer root = stage.GetRootLayer();
            return root.GetMetadataString("comment");
        });
        await Assert.That(publishedComment).IsEqualTo("retry edit");
        await retry.DisposeAsync();
        await Assert.That(Directory.GetFiles(files.Root, ".openusd-source-*")).IsEmpty();
    }

    [Test]
    public async Task PublishSourceLayerSave_CapturedExportRemainsImmutableUntilPublication()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "rollback edit");
        await using ViewerSourceLayerSaveCapture capture = await editor.PrepareSourceLayerSaveAsync();
        await Assert.That(async () => await File.WriteAllBytesAsync(
            capture.Publication.StagingPath, "not a USD layer"u8.ToArray())).Throws<IOException>();

        ViewerSourceLayerSaveResult result = await editor.PublishSourceLayerSaveAsync(capture);

        await Assert.That(result.Message).Contains("Source layer saved");
        await Assert.That(await File.ReadAllTextAsync(files.SourcePath)).Contains("rollback edit");
        await capture.DisposeAsync();
        await Assert.That(Directory.GetFiles(files.Root, ".openusd-source-*")).IsEmpty();
        await Assert.That(await File.ReadAllTextAsync(Path.Combine(files.Root, "sublayer.usda")))
            .IsEqualTo(ViewerPortableReviewFixture.SublayerText);
    }

    [Test]
    public async Task PublishSourceLayerSave_CanceledBeforeCommitPreservesSourceAndCleansStagingOnDispose()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "cancel before commit");
        byte[] original = await File.ReadAllBytesAsync(files.SourcePath);
        string stagingPath;

        await using (ViewerSourceLayerSaveCapture capture = await editor.PrepareSourceLayerSaveAsync())
        {
            stagingPath = capture.Publication.StagingPath;
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.That(async () =>
                    await editor.PublishSourceLayerSaveAsync(capture, cancellationToken: cancellation.Token))
                .Throws<OperationCanceledException>();
            await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(original)).IsTrue();
        }

        await Assert.That(File.Exists(stagingPath)).IsFalse();
        await Assert.That(Directory.GetFiles(files.Root, ".openusd-source-*")).IsEmpty();
    }

    [Test]
    public async Task PublishSourceLayerSave_CanceledWhileQueuedPreservesSourceAndResidentEdit()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "edit queued for publication");
        byte[] original = await File.ReadAllBytesAsync(files.SourcePath);
        await using ViewerSourceLayerSaveCapture capture = await editor.PrepareSourceLayerSaveAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        Task blocker = scheduler.InvokeAsync(_ =>
        {
            entered.SetResult();
            release.Wait();
        }).AsTask();
        using var cancellation = new CancellationTokenSource();
        Task<ViewerSourceLayerSaveResult> pending;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            pending = editor.PublishSourceLayerSaveAsync(capture, cancellationToken: cancellation.Token);
            bool queued = !pending.IsCompleted;
            cancellation.Cancel();
            release.Set();
            await Assert.That(queued).IsTrue();
            await Assert.That(async () => await pending).Throws<OperationCanceledException>();
        }
        finally
        {
            release.Set();
            await blocker;
        }

        await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(original)).IsTrue();
        await Assert.That((await editor.ReadDocumentAsync()).State.Source.HasChanges).IsTrue();
        await Assert.That(editor.RequiresSourceReconciliation).IsFalse();
    }

    [Test]
    public async Task PublishSourceLayerSave_PublishesRootEditThatSurvivesOpenUsdReopen()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        byte[] originalRoot = await File.ReadAllBytesAsync(files.SourcePath);
        byte[] originalSublayer = await File.ReadAllBytesAsync(Path.Combine(files.Root, "sublayer.usda"));
        byte[] originalAsset = await File.ReadAllBytesAsync(Path.Combine(files.Root, "texture.png"));
        await using (UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath))
        {
            UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
                static stage => stage.CaptureReviewSourceBinding());
            await using var editor = new ViewerAuthoredEditController(scheduler, binding);
            await editor.SetSourceEditOptInAsync(true);
            await MarkSourceDirtyAsync(scheduler, "authored source value");
            await using ViewerSourceLayerSaveCapture capture = await editor.PrepareSourceLayerSaveAsync();
            await Assert.That(capture.LayerIdentifier).IsEqualTo(
                await scheduler.InvokeAsync(static stage => stage.RootLayerIdentifier));

            ViewerSourceLayerSaveResult saved = await editor.PublishSourceLayerSaveAsync(capture);

            await Assert.That(saved.Message).Contains("Source layer saved");
            await Assert.That(saved.ReviewBindingRefreshed).IsTrue();
            await Assert.That(editor.CanSaveReview).IsTrue();
            await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(originalRoot)).IsFalse();
        }

        await using UsdStageScheduler reopened = ViewerNativeTestStages.OpenSchedulerOrSkip(files.SourcePath);
        string marker = await reopened.InvokeAsync(stage =>
        {
            using UsdLayer root = stage.GetRootLayer();
            return root.GetMetadataString("comment");
        });
        await Assert.That(marker).IsEqualTo("authored source value");
        await Assert.That((await File.ReadAllBytesAsync(Path.Combine(files.Root, "sublayer.usda")))
            .SequenceEqual(originalSublayer)).IsTrue();
        await Assert.That((await File.ReadAllBytesAsync(Path.Combine(files.Root, "texture.png")))
            .SequenceEqual(originalAsset)).IsTrue();
    }

    [Test]
    public async Task PublishSourceLayerSave_PublishesTheCapturedFileWithoutAnotherReplacement()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "single publication");
        await using ViewerSourceLayerSaveCapture capture = await editor.PrepareSourceLayerSaveAsync();
        byte[] stagedBytes = await capture.Publication.ReadTrustedStagingAsync();
        ViewerPhysicalFileIdentity stagedIdentity = capture.Publication.TrustedStagingIdentity;

        ViewerSourceLayerSaveResult result = await editor.PublishSourceLayerSaveAsync(capture);

        await Assert.That(result.ReviewBindingRefreshed).IsTrue();
        await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(stagedBytes)).IsTrue();
        using FileStream published = ViewerWindowsFiles.OpenReadForReplacement(files.SourcePath, files.SourcePath);
        await Assert.That(ViewerWindowsFiles.GetIdentity(published.SafeFileHandle)).IsEqualTo(stagedIdentity);
    }

    [Test]
    public async Task PublishSourceLayerSave_RestoresOriginalBytesAndRetainsResidentEditOnFailure()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "edit to retain after rollback");
        byte[] original = await File.ReadAllBytesAsync(files.SourcePath);
        UsdLayerEditingState before = await scheduler.InvokeAsync(stage =>
        {
            using UsdLayer root = stage.GetRootLayer();
            return root.GetEditingState();
        });
        await using ViewerSourceLayerSaveCapture capture = await editor.PrepareSourceLayerSaveAsync();
        bool reachedPublication = false;

        IOException? error = await Assert.That(async () =>
            await editor.PublishSourceLayerSaveAsync(capture, afterPublication: () =>
            {
                reachedPublication = true;
                throw new IOException("Injected post-publication failure.");
            })).Throws<IOException>();

        await Assert.That(reachedPublication).IsTrue();
        await Assert.That(error!.Message).Contains("Injected post-publication failure.");
        await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(original)).IsTrue();
        (UsdLayerEditingState State, string Comment) after = await scheduler.InvokeAsync(stage =>
        {
            using UsdLayer root = stage.GetRootLayer();
            return (root.GetEditingState(), root.GetMetadataString("comment"));
        });
        await Assert.That(after.State.Identity).IsEqualTo(before.Identity);
        await Assert.That(after.State.IsDirty).IsTrue();
        await Assert.That(after.State.NativeIsDirty).IsTrue();
        await Assert.That(after.Comment).IsEqualTo("edit to retain after rollback");
        await Assert.That((await editor.ReadDocumentAsync()).State.Source.HasChanges).IsTrue();
    }

    [Test]
    public async Task PublishSourceLayerSave_RollbackPreservesSharedResidentLayer()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler first = UsdStageScheduler.OpenForReview(files.SourcePath);
        await using UsdStageScheduler second = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await first.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        _ = await second.InvokeAsync(static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(first, binding);
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(first, "shared edit to retain after rollback");
        byte[] original = await File.ReadAllBytesAsync(files.SourcePath);
        (UsdLayerEditingState State, string Comment) before = await second.InvokeAsync(stage =>
        {
            using UsdLayer root = stage.GetRootLayer();
            return (root.GetEditingState(), root.GetMetadataString("comment"));
        });
        await Assert.That(before.Comment).IsEqualTo("shared edit to retain after rollback");
        await using ViewerSourceLayerSaveCapture capture = await editor.PrepareSourceLayerSaveAsync();
        bool reachedPublication = false;

        IOException? error = await Assert.That(async () =>
            await editor.PublishSourceLayerSaveAsync(capture, afterPublication: () =>
            {
                reachedPublication = true;
                throw new IOException("Injected shared-layer publication failure.");
            })).Throws<IOException>();

        await Assert.That(reachedPublication).IsTrue();
        await Assert.That(error!.Message).Contains("Injected shared-layer publication failure.");
        await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(original)).IsTrue();
        (UsdLayerEditingState State, string Comment) after = await second.InvokeAsync(stage =>
        {
            using UsdLayer root = stage.GetRootLayer();
            return (root.GetEditingState(), root.GetMetadataString("comment"));
        });
        await Assert.That(after.State.Identity).IsEqualTo(before.State.Identity);
        await Assert.That(after.State.IsDirty).IsTrue();
        await Assert.That(after.State.NativeIsDirty).IsTrue();
        await Assert.That(after.Comment).IsEqualTo(before.Comment);
        await Assert.That((await editor.ReadDocumentAsync()).State.Source.HasChanges).IsTrue();
    }

    [Test]
    public async Task PublishSourceLayerSave_RollbackConflictDisablesTheStaleBinding()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        var address = new UsdLayerEditAddress("/Body.review:value", UsdLayerEditField.Default);
        await editor.ApplyAsync(await editor.CaptureAsync([address]),
            [UsdLayerEdit.Set(address, UsdLayerEditValue.FromDouble(47), "double")], "Pending review");
        ViewerReviewSaveCapture reviewCapture = await editor.PrepareReviewSaveAsync(files.DestinationPath);
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "resident edit after conflict");
        byte[] original = await File.ReadAllBytesAsync(files.SourcePath);
        byte[] external = "#usda 1.0\n# external replacement\n"u8.ToArray();
        await using ViewerSourceLayerSaveCapture capture = await editor.PrepareSourceLayerSaveAsync();
        int notifications = 0;
        editor.Changed += () => Interlocked.Increment(ref notifications);
        Task<ViewerReviewSaveResult>? pendingReview = null;
        Task<ViewerSourceLayerSaveCapture>? pendingSourceCapture = null;
        Task<ViewerReviewSaveCapture>? pendingReviewCapture = null;
        Task<UsdReviewDocument>? pendingRecoveryCapture = null;
        string recoveryPath = Path.Combine(files.Root, "queued-recovery.urd");

        IOException? error = await Assert.That(async () =>
            await editor.PublishSourceLayerSaveAsync(capture, afterPublication: () =>
            {
                pendingReview = editor.PublishReviewSaveAsync(reviewCapture);
                pendingSourceCapture = editor.PrepareSourceLayerSaveAsync();
                pendingReviewCapture = editor.PrepareReviewSaveAsync(files.DestinationPath);
                pendingRecoveryCapture = editor.CaptureRecoveryDocumentAsync(
                    recoveryPath, retiring: false, CancellationToken.None);
                capture.Publication.ReleasePublishedGuard();
                ViewerSourceLayerPublicationTests.ReplaceFileByHandle(files.SourcePath, external);
                throw new IOException("Injected post-publication conflict.");
            })).Throws<IOException>();

        await Assert.That(error!.Message).Contains("Injected post-publication conflict.");
        await Assert.That(error.Message).Contains(capture.Publication.BackupPath);
        await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(external)).IsTrue();
        await Assert.That((await File.ReadAllBytesAsync(capture.Publication.BackupPath))
            .SequenceEqual(original)).IsTrue();
        await Assert.That(editor.CanSaveReview).IsFalse();
        await Assert.That(editor.CanSaveSource).IsFalse();
        await Assert.That(notifications).IsEqualTo(1);
        Task<ViewerReviewSaveResult> reviewTask = pendingReview ??
            throw new InvalidOperationException("Review publication was not queued.");
        InvalidOperationException? reviewError = await Assert.That(async () => await reviewTask)
            .Throws<InvalidOperationException>();
        await Assert.That(reviewError!.Message).Contains("verified source changed");
        Task<ViewerSourceLayerSaveCapture> sourceCaptureTask = pendingSourceCapture ??
            throw new InvalidOperationException("Source capture was not queued.");
        InvalidOperationException? sourceCaptureError = await Assert.That(async () =>
        {
            await using ViewerSourceLayerSaveCapture unexpected = await sourceCaptureTask;
        }).Throws<InvalidOperationException>();
        await Assert.That(sourceCaptureError!.Message).Contains("verified source changed");
        Task<ViewerReviewSaveCapture> reviewCaptureTask = pendingReviewCapture ??
            throw new InvalidOperationException("Review capture was not queued.");
        InvalidOperationException? reviewCaptureError = await Assert.That(async () => await reviewCaptureTask)
            .Throws<InvalidOperationException>();
        await Assert.That(reviewCaptureError!.Message).Contains("verified source changed");
        Task<UsdReviewDocument> recoveryTask = pendingRecoveryCapture ??
            throw new InvalidOperationException("Recovery capture was not queued.");
        InvalidOperationException? recoveryError = await Assert.That(async () => await recoveryTask)
            .Throws<InvalidOperationException>();
        await Assert.That(recoveryError!.Message).Contains("verified source changed");
        await Assert.That(File.Exists(files.DestinationPath)).IsFalse();
        await Assert.That(File.Exists(recoveryPath)).IsFalse();
        await Assert.That((await editor.ReadDocumentAsync()).State.Source.HasChanges).IsTrue();
        string residentComment = await scheduler.InvokeAsync(stage =>
        {
            using UsdLayer root = stage.GetRootLayer();
            return root.GetMetadataString("comment");
        });
        await Assert.That(residentComment).IsEqualTo("resident edit after conflict");
        await Assert.That(editor.RequiresSourceReconciliation).IsTrue();
        await Assert.That(editor.CanAdoptReview).IsFalse();
        InvalidOperationException? adoptionError = await Assert.That(async () => await editor.AdoptIntoReviewAsync())
            .Throws<InvalidOperationException>();
        await Assert.That(adoptionError!.Message).Contains("Reopen");
    }

    [Test]
    public async Task PublishSourceLayerSave_DoesNotOverwriteReplacementAfterPublication()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "published resident edit");
        await using ViewerSourceLayerSaveCapture capture = await editor.PrepareSourceLayerSaveAsync();
        byte[] external = "#usda 1.0\n# replacement after publication\n"u8.ToArray();
        bool reachedPublication = false;
        bool substituted = false;
        IOException? replacementFailure = null;
        ViewerSourceLayerSaveResult? result = null;
        Exception? saveFailure = null;

        try
        {
            result = await editor.PublishSourceLayerSaveAsync(capture, afterPublication: () =>
            {
                reachedPublication = true;
                try
                {
                    ViewerSourceLayerPublicationTests.ReplaceFileByHandle(files.SourcePath, external);
                    substituted = true;
                }
                catch (IOException error)
                {
                    replacementFailure = error;
                }
            });
        }
        catch (Exception error) when (
            error is IOException or InvalidOperationException or OpenUsdNativeException)
        {
            saveFailure = error;
        }

        await Assert.That(reachedPublication).IsTrue();
        if (substituted)
        {
            await Assert.That((await File.ReadAllBytesAsync(files.SourcePath)).SequenceEqual(external)).IsTrue();
            if (result is not null)
            {
                await Assert.That(result.ReviewBindingRefreshed).IsFalse();
                await Assert.That(editor.CanSaveReview).IsFalse();
            }
        }
        else
        {
            await Assert.That(replacementFailure).IsNotNull();
            await Assert.That(saveFailure).IsNull();
            await Assert.That(result).IsNotNull();
            await Assert.That(await File.ReadAllTextAsync(files.SourcePath)).Contains("published resident edit");
        }
        string residentComment = await scheduler.InvokeAsync(stage =>
        {
            using UsdLayer root = stage.GetRootLayer();
            return root.GetMetadataString("comment");
        });
        await Assert.That(residentComment).IsEqualTo("published resident edit");
    }

    [Test]
    public async Task PublishSourceLayerSave_RebindsActiveSavedReviewAndRequiresResave()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        var address = new UsdLayerEditAddress("/Body.review:value", UsdLayerEditField.Default);
        await editor.ApplyAsync(await editor.CaptureAsync([address]),
            [UsdLayerEdit.Set(address, UsdLayerEditValue.FromDouble(47), "double")], "Saved review value");
        ViewerReviewSaveResult initialReview =
            await editor.PublishReviewSaveAsync(await editor.PrepareReviewSaveAsync(files.DestinationPath));
        await Assert.That(initialReview.Acknowledged).IsTrue();
        await Assert.That((await editor.ReadDocumentAsync()).HasChanges).IsFalse();

        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "source changed under review");
        await using ViewerSourceLayerSaveCapture sourceCapture = await editor.PrepareSourceLayerSaveAsync();
        ViewerSourceLayerSaveResult sourceSaved = await editor.PublishSourceLayerSaveAsync(sourceCapture);

        await Assert.That(sourceSaved.ReviewBindingRefreshed).IsTrue();
        await Assert.That(editor.CanSaveReview).IsTrue();
        await Assert.That(editor.SavedReviewPath).IsNull();
        await Assert.That((await editor.ReadDocumentAsync()).State.Review!.HasChanges).IsTrue();
        UsdLayerAuthoredOpinion retained = (await editor.CaptureAsync([address])).Snapshot.Opinions[0];
        await Assert.That(retained.Value.AsDouble()).IsEqualTo(47d);
        await sourceCapture.DisposeAsync();

        ViewerReviewSaveCapture refreshedReview = await editor.PrepareReviewSaveAsync(files.DestinationPath);
        UsdReviewSourceBinding refreshedBinding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await Assert.That(Path.GetFullPath(refreshedReview.Document.SourceRootPath))
            .IsEqualTo(Path.GetFullPath(files.SourcePath));
        await Assert.That(refreshedReview.Document.SourceFingerprint)
            .IsEqualTo(refreshedBinding.SourceFingerprint);
        await Assert.That(refreshedReview.Document.SourceFingerprint)
            .IsNotEqualTo(initialReview.Document.SourceFingerprint);
        ViewerReviewSaveResult resaved = await editor.PublishReviewSaveAsync(refreshedReview);
        await Assert.That(resaved.Acknowledged).IsTrue();
        await Assert.That(editor.SavedReviewPath).IsEqualTo(files.DestinationPath);
        await Assert.That((await editor.ReadDocumentAsync()).State.Review!.HasChanges).IsFalse();
        await Assert.That(await File.ReadAllBytesAsync(files.SourcePath)).IsNotEmpty();
    }

    [Test]
    public async Task PublishSourceLayerSave_ReportsCommittedSourceAndDisablesReviewWhenBindingRefreshFails()
    {
        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        await using UsdStageScheduler scheduler = UsdStageScheduler.OpenForReview(files.SourcePath);
        UsdReviewSourceBinding binding = await scheduler.InvokeAsync(
            static stage => stage.CaptureReviewSourceBinding());
        await using var editor = new ViewerAuthoredEditController(scheduler, binding);
        var address = new UsdLayerEditAddress("/Body.review:value", UsdLayerEditField.Default);
        await editor.ApplyAsync(await editor.CaptureAsync([address]),
            [UsdLayerEdit.Set(address, UsdLayerEditValue.FromDouble(47), "double")], "Review value");
        await editor.PublishReviewSaveAsync(await editor.PrepareReviewSaveAsync(files.DestinationPath));
        await editor.SetSourceEditOptInAsync(true);
        await MarkSourceDirtyAsync(scheduler, "committed despite stale dependency");
        await using ViewerSourceLayerSaveCapture capture = await editor.PrepareSourceLayerSaveAsync();
        await File.WriteAllTextAsync(
            Path.Combine(files.Root, "sublayer.usda"), "#usda 1.0\ndef Xform \"ChangedDependency\" {}\n");

        ViewerSourceLayerSaveResult result = await editor.PublishSourceLayerSaveAsync(capture);

        await Assert.That(result.ReviewBindingRefreshed).IsFalse();
        await Assert.That(result.Message).Contains("Source layer saved");
        await Assert.That(result.Message).Contains("reopened");
        await Assert.That(editor.CanSaveReview).IsFalse();
        await Assert.That(async () => await editor.PrepareReviewSaveAsync(files.DestinationPath))
            .Throws<NotSupportedException>();
        await Assert.That((await File.ReadAllTextAsync(files.SourcePath))
            .Contains("committed despite stale dependency", StringComparison.Ordinal)).IsTrue();
        await Assert.That(await File.ReadAllTextAsync(Path.Combine(files.Root, "sublayer.usda")))
            .Contains("ChangedDependency");
        await Assert.That(editor.RequiresSourceReconciliation).IsTrue();
        await Assert.That(editor.CanAdoptReview).IsFalse();
        InvalidOperationException? adoptionError = await Assert.That(async () => await editor.AdoptIntoReviewAsync())
            .Throws<InvalidOperationException>();
        await Assert.That(adoptionError!.Message).Contains("Reopen");
    }

    private static async Task MarkSourceDirtyAsync(UsdStageScheduler scheduler, string marker)
    {
        await scheduler.EditAsync(stage =>
        {
            using UsdLayer root = stage.GetRootLayer();
            root.SetMetadata("comment", marker);
        }, UsdStageInvalidationKind.Property);
    }
}
