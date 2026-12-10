// Copyright (c) marcschier. Licensed under the MIT License.

using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUsd.Editing;

namespace OpenUsd.Viewer.Tests;

[NotInParallel]
public sealed class ViewerSourceRecoveryNativeTests
{
    [Test]
    public async Task PublishingSourceRefreshesRecoveryWithoutAnotherReviewEdit()
    {
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("OPENUSD_VIEWER_PORTABLE_SMOKE") != "1")
        {
            Skip.Test("Run alone with OPENUSD_VIEWER_PORTABLE_SMOKE=1 on a Windows desktop.");
        }

        using ViewerPortableReviewFixture files = await ViewerPortableReviewFixture.CreateAsync();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        using var dispatcherLifetime = new CancellationTokenSource();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string statusFile = Path.Combine(files.Root, "viewer-status.log");
        string? previousStatusFile = Environment.GetEnvironmentVariable("OPENUSD_STATUS_FILE");
        Thread? thread = null;
        bool started = false;
        bool stopped = true;
        try
        {
            Environment.SetEnvironmentVariable("OPENUSD_STATUS_FILE", statusFile);
            thread = new Thread(() =>
            {
                try
                {
                    Program.BuildAvaloniaApp().SetupWithoutStarting();
                    _ = Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        try
                        {
                            await ExerciseAsync(files, statusFile, lifetime.Token);
                            completed.TrySetResult();
                        }
                        catch (Exception exception)
                        {
                            completed.TrySetException(exception);
                        }
                        finally
                        {
                            dispatcherLifetime.Cancel();
                        }
                    });
                    Dispatcher.UIThread.MainLoop(dispatcherLifetime.Token);
                }
                catch (Exception exception)
                {
                    completed.TrySetException(exception);
                }
            })
            {
                IsBackground = true,
                Name = "Viewer source recovery native test"
            };
            if (OperatingSystem.IsWindows())
            {
                thread.SetApartmentState(ApartmentState.STA);
            }
            thread.Start();
            started = true;
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            lifetime.Cancel();
            dispatcherLifetime.Cancel();
            if (started)
            {
                stopped = thread!.Join(TimeSpan.FromSeconds(5));
            }
            try
            {
                if (started && stopped)
                {
                    Environment.SetEnvironmentVariable("OPENUSD_STATUS_FILE", null);
                    ViewerStartupOptions.Initialize([]);
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("OPENUSD_STATUS_FILE", previousStatusFile);
            }
        }
        await Assert.That(stopped).IsTrue();
    }

    private static async Task ExerciseAsync(
        ViewerPortableReviewFixture files, string statusFile, CancellationToken timeout)
    {
        var opened = new TaskCompletionSource<ViewerStageSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        ViewerStartupOptions.Initialize(new ViewerHostOptions
        {
            StagePath = files.SourcePath,
            Renderer = "Storm",
            PluginPath = Environment.GetEnvironmentVariable("OPENUSD_PLUGIN_PATH"),
            StageReadyAsync = (session, _) =>
            {
                opened.TrySetResult(session);
                return Task.CompletedTask;
            }
        });
        string settingsRoot = Path.Combine(files.Root, "source-recovery-settings");
        using var settings = new ViewerSettingsStore(settingsRoot);
        using var recovery = new ViewerRecoveryStore(Path.Combine(settingsRoot, "review-recovery"));
        string key = files.SourcePath.ToUpperInvariant();
        string checkpointPath = recovery.GetCheckpointPath(key);
        var main = new MainWindow(new RecentStageStore(settingsRoot), settings);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        main.Closed += (_, _) => closed.TrySetResult();
        try
        {
            main.Show();
            ViewerStageSession session = await opened.Task.WaitAsync(timeout);
            await EditReviewAsync(main, timeout);
            await WaitAsync(() => RecoveryUpdateCount(statusFile) >= 1, timeout);
            await Assert.That(File.Exists(checkpointPath)).IsTrue();
            ViewerDocumentRecovery initial = await recovery.LoadAsync(key, timeout) ??
                throw new InvalidOperationException("The initial recovery checkpoint was not written.");
            ulong reviewRevision = await session.Scheduler.InvokeAsync(static stage =>
            {
                using UsdLayer review = stage.GetUserReviewLayer();
                return review.GetEditingState().Revision;
            }, timeout);

            await session.Scheduler.EditAsync(stage =>
            {
                using UsdLayer root = stage.GetRootLayer();
                root.SetMetadata("comment", "source saved after recovery");
            }, UsdStageInvalidationKind.Property, timeout);
            MenuItem sourceSave = Required<MenuItem>(main, "SaveSourceMenuItem");
            await WaitAsync(() => sourceSave.IsEnabled, timeout);
            await Assert.That(SourceStatus(main)).Contains("Source dirty: True");
            sourceSave.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitAsync(() => main.OwnedWindows.OfType<DocumentActionWindow>().Any(), timeout);
            DocumentActionWindow confirmation = main.OwnedWindows.OfType<DocumentActionWindow>().Single();
            Required<Button>(confirmation, "AcceptDocumentActionButton")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitAsync(() =>
            {
                string status = Required<TextBlock>(main, "ViewerStatus").Text ?? string.Empty;
                if (status.StartsWith("Error: Source publication did not complete:", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(status);
                }
                return SourceStatus(main).Contains("Source dirty: False", StringComparison.Ordinal);
            }, timeout);

            UsdReviewSourceBinding refreshed = await session.Scheduler.InvokeAsync(
                static stage => stage.CaptureReviewSourceBinding(), timeout);
            await Assert.That(refreshed.SourceFingerprint).IsNotEqualTo(initial.Binding.SourceFingerprint);
            await Assert.That(await session.Scheduler.InvokeAsync(static stage =>
            {
                using UsdLayer review = stage.GetUserReviewLayer();
                return review.GetEditingState().Revision;
            }, timeout)).IsEqualTo(reviewRevision);

            var wait = Stopwatch.StartNew();
            while (RecoveryUpdateCount(statusFile) < 2 && wait.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(100, timeout);
            }
            ViewerDocumentRecovery current = await recovery.LoadAsync(key, timeout) ??
                throw new InvalidOperationException("The review recovery checkpoint disappeared.");
            await Assert.That(current.Binding.SourceFingerprint).IsEqualTo(refreshed.SourceFingerprint);
            UsdReviewDocument document = UsdReviewDocument.Read(current.CopyPayload(), files.SourcePath);
            await using ViewerPreparedDocument prepared = await ViewerPreparedDocument.OpenReviewAsync(
                document, files.SourcePath, null, recovery: true, timeout);
            await Assert.That(await prepared.Scheduler.InvokeAsync(
                static stage => stage.GetPrim("/Body").GetDouble("review:value"), timeout)).IsEqualTo(47d);
        }
        finally
        {
            main.Close();
            for (int attempt = 0; attempt < 100 && !closed.Task.IsCompleted; attempt++)
            {
                foreach (Window window in main.OwnedWindows.ToArray())
                {
                    window.FindControl<Button>("DiscardDocumentChangesButton")?
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    window.FindControl<Button>("CancelDocumentActionButton")?
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                await Task.Delay(50, CancellationToken.None);
            }
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
    }

    private static async Task EditReviewAsync(MainWindow main, CancellationToken timeout)
    {
        TreeView hierarchy = Required<TreeView>(main, "StageHierarchy");
        hierarchy.SelectedItem = hierarchy.Items.OfType<TreeViewItem>().Single(
            static item => item.Tag is ViewerHierarchyTreeNode { Entry.Path: "/Body" });
        MenuItem edit = Required<MenuItem>(main, "EditPropertyMenuItem");
        await WaitAsync(() => edit.IsEnabled, timeout);
        edit.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await WaitAsync(() => main.OwnedWindows.OfType<PropertyEditWindow>().Any(), timeout);
        PropertyEditWindow property = main.OwnedWindows.OfType<PropertyEditWindow>().Single();
        ComboBox selector = Required<ComboBox>(property, "PropertySelector");
        await WaitAsync(() => selector.IsEnabled, timeout);
        selector.SelectedItem = selector.Items.OfType<string>()
            .Single(static item => item.StartsWith("review:value (", StringComparison.Ordinal));
        Button apply = Required<Button>(property, "SetPropertyButton");
        await WaitAsync(() => apply.IsEnabled, timeout);
        Required<TextBox>(property, "PropertyValue").Text = "47";
        apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitAsync(() => Required<TextBlock>(property, "PropertyEditStatus").Text == "Review edit applied.",
            timeout);
        await property.CloseAsync();
    }

    private static async Task WaitAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(20, cancellationToken);
        }
    }

    private static int RecoveryUpdateCount(string statusFile)
    {
        if (!File.Exists(statusFile))
        {
            return 0;
        }
        using var stream = new FileStream(
            statusFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split(
            "A bounded native review recovery checkpoint was updated.", StringSplitOptions.None).Length - 1;
    }

    private static string SourceStatus(MainWindow main) =>
        ToolTip.GetTip(Required<TextBlock>(main, "DocumentEditStatus")) as string ?? string.Empty;

    private static T Required<T>(Control owner, string name) where T : Control =>
        owner.FindControl<T>(name) ?? throw new InvalidOperationException($"Missing control '{name}'.");
}
