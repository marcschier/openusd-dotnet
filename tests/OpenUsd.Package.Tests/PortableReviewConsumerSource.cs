// Copyright (c) marcschier. Licensed under the MIT License.

namespace OpenUsd.Package.Tests;

internal static class PortableReviewConsumerSource
{
    internal const string Text =
        """"
using System;
using System.IO;
using System.Linq;
using System.Text;
using OpenUsd;
using OpenUsd.Editing;

namespace PackageExecutionConsumer;

internal static class PortableReviewConsumer
{
    internal static bool Run()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "portable-review-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string sourcePath = Path.Combine(directory, "source.usda");
        string sublayerPath = Path.Combine(directory, "sublayer.usda");
        string documentPath = Path.Combine(directory, "review.urd");
        byte[] original = Encoding.UTF8.GetBytes(
            "#usda 1.0\n(\n    defaultPrim = \"World\"\n    subLayers = [@sublayer.usda@]\n)\n" +
            "def Xform \"World\"\n{\n    double weight = 7\n}\n");
        byte[] sublayerOriginal = Encoding.UTF8.GetBytes(
            "#usda 1.0\ndef \"FromSublayer\"\n{\n    double weight = 5\n}\n");
        File.WriteAllBytes(sourcePath, original);
        File.WriteAllBytes(sublayerPath, sublayerOriginal);
        UsdReviewDocument captured;
        using (UsdStage stage = UsdStage.OpenForReview(sourcePath))
        {
            UsdReviewSourceBinding source = stage.CaptureReviewSourceBinding();
            using UsdLayer root = stage.GetRootLayer();
            using UsdLayer session = stage.GetSessionLayer();
            using UsdLayer sublayer = stage.GetLocalLayer(stage.GetLayerStackIdentifiers().Single(
                static identifier => Path.GetFileName(identifier) == "sublayer.usda"));
            if (!CaptureOnly(stage, root, UsdLayerRole.Root, "/World.weight", source) ||
                !CaptureOnly(stage, sublayer, UsdLayerRole.Local, "/FromSublayer.weight", source) ||
                !CaptureOnly(stage, session, UsdLayerRole.SessionContainer, "/World.denied", source))
            {
                return false;
            }
            using UsdLayer review = stage.GetUserReviewLayer();
            var address = new UsdLayerEditAddress("/World.weight", UsdLayerEditField.Default);
            UsdLayerAuthoredSnapshot before = review.CaptureAuthored([address]);
            UsdLayerEditResult edit = review.CompareAndApply(before,
                [UsdLayerEdit.Set(address, UsdLayerEditValue.FromDouble(47), "double")]);
            if (edit.Outcome != UsdLayerEditOutcome.Applied || edit.AfterSnapshot is null)
            {
                return false;
            }
            UsdLayerEditResult undone = review.CompareAndRestore(edit.AfterSnapshot, before);
            if (undone.Outcome != UsdLayerEditOutcome.Applied || undone.AfterSnapshot is null)
            {
                return false;
            }
            UsdLayerEditResult redone = review.CompareAndRestore(undone.AfterSnapshot, edit.AfterSnapshot);
            if (redone.Outcome != UsdLayerEditOutcome.Applied || redone.AfterSnapshot is null)
            {
                return false;
            }
            captured = review.CaptureReviewDocument(source, documentPath);
            if (File.Exists(documentPath) || captured.ByteLength == 0 || source.Dependencies.Count == 0)
            {
                return false;
            }
            File.WriteAllBytes(documentPath, captured.CopyBytes());
            if (!review.AcknowledgeSaved(captured) || review.GetEditingState().IsDirty)
            {
                return false;
            }
        }
        byte[] documentBytes = File.ReadAllBytes(documentPath);
        UsdReviewDocumentInfo inspection = UsdReviewDocument.Inspect(documentBytes);
        if (inspection.DocumentByteLength != documentBytes.Length ||
            !string.Equals(Path.GetFullPath(inspection.SourceRootPath), Path.GetFullPath(sourcePath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return false;
        }
        UsdReviewDocument read = UsdReviewDocument.Read(documentBytes, sourcePath);
        using (UsdStage reopened = UsdStage.OpenForReview(sourcePath))
        {
            UsdReviewDocumentImportResult imported = reopened.ImportReviewDocument(
                read, reopened.CaptureReviewSourceBinding());
            using UsdLayer review = reopened.GetUserReviewLayer();
            if (imported.Outcome != UsdLayerEditOutcome.Applied ||
                imported.AfterState?.Identity != review.GetEditingState().Identity ||
                !captured.HasSamePayload(read) || review.AcknowledgeSaved(read) ||
                reopened.GetPrim("/World").GetDouble("weight") != 47 ||
                reopened.GetDefaultPrim().Path != "/World")
            {
                return false;
            }
        }
        return File.ReadAllBytes(sourcePath).SequenceEqual(original) &&
            File.ReadAllBytes(sublayerPath).SequenceEqual(sublayerOriginal);
    }

    private static bool CaptureOnly(
        UsdStage stage, UsdLayer layer, UsdLayerRole role, string path, UsdReviewSourceBinding source)
    {
        UsdLayerEditingState beforeState = layer.GetEditingState();
        var address = new UsdLayerEditAddress(path, UsdLayerEditField.Default);
        UsdLayerAuthoredSnapshot before = layer.CaptureAuthored([address]);
        ulong serial = stage.ChangeSerial;
        string editTarget = stage.EditTargetLayerIdentifier;
        UsdLayerEditResult apply = layer.CompareAndApply(before,
            [UsdLayerEdit.Set(address, UsdLayerEditValue.FromDouble(12), "double")]);
        if (apply.Outcome != UsdLayerEditOutcome.NotEditable || apply.AfterSnapshot is not null ||
            string.IsNullOrWhiteSpace(apply.Diagnostic))
        {
            return false;
        }
        UsdLayerEditResult restore = layer.CompareAndRestore(before, before);
        if (restore.Outcome != UsdLayerEditOutcome.NotEditable || restore.AfterSnapshot is not null ||
            string.IsNullOrWhiteSpace(restore.Diagnostic))
        {
            return false;
        }
        UsdLayerEditingState afterState = layer.GetEditingState();
        return beforeState.Role == role && beforeState.CurrentlyLocal && beforeState.PermissionToEdit &&
            !beforeState.CanAttemptAuthoredEdits &&
            afterState.Identity == beforeState.Identity && afterState.Revision == beforeState.Revision &&
            afterState.IsDirty == beforeState.IsDirty && afterState.NativeIsDirty == beforeState.NativeIsDirty &&
            before.HasSamePayload(layer.CaptureAuthored([address])) &&
            stage.ChangeSerial == serial && stage.EditTargetLayerIdentifier == editTarget &&
            source.HasSamePayload(stage.CaptureReviewSourceBinding());
    }
}
"""";
}
