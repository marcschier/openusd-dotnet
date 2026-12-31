// Copyright (c) marcschier. Licensed under the MIT License.

using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenUsd.Native.Tests;

/// <summary>
/// Guards structural properties of the workflow files that nothing else can
/// see until a release run reaches the job in question.
/// </summary>
/// <remarks>
/// Shipping 0.5.0-alpha took six release runs. Four of the five failures were
/// the first time the failing gate had ever executed, because
/// <c>package.yml</c> and <c>release.yml</c> only run from a release and a
/// release is the most expensive way to discover anything: each attempt costs
/// hours, and the fix cannot be verified except by another release.
///
/// Two of those failures are structural rather than behavioural, so they can be
/// caught here in milliseconds:
///
/// The publish job gained a step that reads <c>eng/pack-packages.ps1</c>, and
/// that job had never needed a checkout because publishing consumes only
/// artifacts and credentials. It failed with "The term './eng/pack-packages.ps1'
/// is not recognized" after every artifact in the release had already been
/// built. actionlint does not model this, and no amount of local testing would,
/// because locally the file is always present.
///
/// And the package execution gates ran nowhere but a release, which is what
/// made the other three defects expensive. That is now a
/// <c>workflow_run</c> trigger, and this pins it so it cannot quietly revert to
/// release-only.
///
/// Both properties are read out of the workflow files rather than restated, so
/// this cannot pass against a stale copy of the expectation.
/// </remarks>
public sealed class WorkflowStructureContractTests
{
    [Test]
    public async Task ReleaseCheckpointConsumersUseTheProducingAttemptReceipt()
    {
        string root = FindRepositoryRoot();
        string workflow = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "release-validation-checkpoint.yml"));
        string producer = ReadJob(workflow, "shader-receipts");
        string upload = ReadStep(producer, "Upload verified shader receipts");
        await Assert.That(workflow).Contains("  actions: read");
        await Assert.That(producer)
            .Contains("artifact_id: ${{ steps.shader_receipt.outputs.artifact-id }}");
        await Assert.That(upload).Contains("id: shader_receipt");
        await Assert.That(upload)
            .Contains("name: shader-receipts-${{ github.run_id }}-${{ github.run_attempt }}");
        await Assert.That(upload).Contains("if-no-files-found: error");

        foreach (string jobName in new[] { "primitive-transport", "d3d12-probes", "metal-link" })
        {
            string job = ReadJob(workflow, jobName);
            string guard = ReadStep(job, "Validate shader receipt identity");
            string download = ReadStep(job, "Download verified shader receipts");
            await Assert.That(job).Contains("needs: shader-receipts");
            await Assert.That(guard)
                .Contains("SHADER_RECEIPT_ARTIFACT_ID: ${{ needs.shader-receipts.outputs.artifact_id }}");
            await Assert.That(guard).Contains("-notmatch '^[1-9][0-9]*$'");
            await Assert.That(guard).Contains("throw ");
            await Assert.That(download)
                .Contains("artifact-ids: ${{ needs.shader-receipts.outputs.artifact_id }}");
            await Assert.That(download).Contains("github-token: ${{ github.token }}");
            await Assert.That(download).Contains("run-id: ${{ github.run_id }}");
            await Assert.That(download).Contains("merge-multiple: true");
            await Assert.That(download).DoesNotContain("name: shader-receipts-");
            await Assert.That(job.IndexOf("      - name: Validate shader receipt identity", StringComparison.Ordinal))
                .IsLessThan(job.IndexOf("      - name: Download verified shader receipts", StringComparison.Ordinal));
        }
    }

    [Test]
    public async Task MetalVolumeReproductionUsesTheSourceBoundPayloadAndExactCases()
    {
        string root = FindRepositoryRoot();
        string workflow = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "release-validation-checkpoint.yml"));
        string producer = ReadJob(workflow, "metal-link");
        string build = ReadStep(producer, "Build source-bound Metal volume payload");
        string upload = ReadStep(producer, "Upload source-bound Metal volume payload");
        await Assert.That(producer)
            .Contains("volume_payload_artifact_id: ${{ steps.volume_payload.outputs.artifact-id }}");
        await Assert.That(build).Contains("dotnet build $project -c Release -f net10.0 --no-restore");
        await Assert.That(build).Contains("$head -cne $env:EXPECTED_HEAD");
        await Assert.That(build).Contains("$libraryHash -cne $sourceLibraryHash");
        await Assert.That(build).Contains("shaderReceiptArtifactId = $env:SHADER_RECEIPT_ARTIFACT_ID");
        await Assert.That(build).Contains("archiveSha256 = ");
        await Assert.That(build).Contains("assemblySha256 = ");
        await Assert.That(build).Contains("metalLibrarySha256 = ");
        await Assert.That(upload).Contains("id: volume_payload");
        await Assert.That(upload).Contains("if-no-files-found: error");

        string consumer = ReadJob(workflow, "metal-volume-repro");
        string guard = ReadStep(consumer, "Validate Metal payload identity");
        string download = ReadStep(consumer, "Download source-bound Metal payload");
        string verify = ReadStep(consumer, "Verify and unpack Metal payload");
        string run = ReadStep(consumer, "Run targeted Metal volume reproduction");
        string evidence = ReadStep(consumer, "Upload targeted Metal volume report");
        await Assert.That(consumer).Contains("needs: [shader-receipts, metal-link]");
        await Assert.That(consumer).Contains("ref: ${{ github.event.pull_request.head.sha }}");
        await Assert.That(guard).Contains("-notmatch '^[1-9][0-9]*$'");
        await Assert.That(download)
            .Contains("artifact-ids: ${{ needs.metal-link.outputs.volume_payload_artifact_id }}");
        await Assert.That(download).Contains("github-token: ${{ github.token }}");
        await Assert.That(download).Contains("run-id: ${{ github.run_id }}");
        await Assert.That(verify).Contains("$receipt.sourceHead -cne $head");
        await Assert.That(verify).Contains("$receipt.runId -cne [string]$env:GITHUB_RUN_ID");
        await Assert.That(verify)
            .Contains("$receipt.shaderReceiptArtifactId -cne $env:SHADER_RECEIPT_ARTIFACT_ID");
        await Assert.That(verify).Contains("$receipt.archiveSha256 -cne ");
        await Assert.That(verify).Contains("$receipt.assemblySha256 -cne ");
        await Assert.That(verify).Contains("$receipt.metalLibrarySha256 -cne ");
        await Assert.That(run).Contains(
            "Method = 'LargeFiniteDensityInThinFieldRemainsVisible'; Minimum = 8");
        await Assert.That(run).Contains(
            "Method = 'OverlappingHighFiniteTintsMatchTheIndependentComposite'; Minimum = 10");
        await Assert.That(run).Contains("-MinimumExpectedTests $case.Minimum");
        await Assert.That(run).Contains(
            "/*/*/VolumeCameraJointPassConformanceTests/$($case.Method)");
        await Assert.That(run).Contains("Assert-MetalVolumeReproReport");
        await Assert.That(run).Contains("-Method $case.Method");
        await Assert.That(run).Contains("$reportTime -lt $started");
        await Assert.That(evidence).Contains("if: always()");
        await Assert.That(consumer.IndexOf(
            "      - name: Validate Metal payload identity",
            StringComparison.Ordinal))
            .IsLessThan(consumer.IndexOf(
                "      - name: Download source-bound Metal payload",
                StringComparison.Ordinal));
        await Assert.That(consumer.IndexOf(
            "      - name: Verify and unpack Metal payload",
            StringComparison.Ordinal))
            .IsLessThan(consumer.IndexOf(
                "      - name: Run targeted Metal volume reproduction",
                StringComparison.Ordinal));
    }

    [Test]
    public async Task TransmissionGateRequiresExactBackendIdentitiesAndRetainsExecutionReceipts()
    {
        string root = FindRepositoryRoot();
        string render = await File.ReadAllTextAsync(Path.Combine(root, ".github", "workflows", "render.yml"));
        foreach ((string jobName, string platform, string title) in new[]
        {
            ("windows-wgl", "Windows", "windows"),
            ("linux-presentation", "Linux", "linux"),
        })
        {
            string job = ReadJob(render, jobName);
            string step = ReadStep(job,
                $"Execute required {platform} cubic, shadow and camera conformance");
            await Assert.That(step).Contains("if: steps.native-ready.outputs.ready == 'true'");
            await Assert.That(step).Contains("dotnet build $project -c Release -f net10.0");
            await Assert.That(step).Contains("./eng/run-silk-cubic-shadow-conformance.ps1 -Configuration Release");
            await Assert.That(step).Contains("OPENUSD_DIRECT_LIGHT_EXECUTION_REQUIRED: '1'");
            await Assert.That(job).Contains($"path: artifacts/silk-cubic-shadow-conformance/{title}");
            await Assert.That(job).Contains($"steps.{title}-cubic-shadow.outcome == 'failure'");
            await Assert.That(job).Contains("./eng/test-silk-cubic-shadow-report.ps1");
        }
        await Assert.That(ReadStep(ReadJob(render, "windows-wgl"),
            "Execute required Windows cubic, shadow and camera conformance"))
            .Contains("OPENUSD_REQUIRE_SWIFTSHADER: '1'");
        string runner = await File.ReadAllTextAsync(Path.Combine(root, "eng", "run-silk-cubic-shadow-conformance.ps1"));
        await Assert.That(runner).Contains("Class = 'SilkShadowTransmissionConformanceTests'");
        await Assert.That(runner).Contains("-RequireNoSkips ($entry.Id -cne 'camera' -and");
        await Assert.That(runner).Contains("($entry.Id -cnotin @('transmission', 'finite-area') -or -not $IsLinux)");
        await Assert.That(runner).Contains("Class = 'SilkFiniteAreaShadowTests'");
        await Assert.That(runner).Contains("-ExpectedSha256 $result.rawReportSha256");
        await Assert.That(runner).Contains("-PriorReportPaths $priorReports");
        await Assert.That(runner).Contains("$($entry.Id).execution.json");
        string guard = await File.ReadAllTextAsync(Path.Combine(root, "eng", "silk-cubic-shadow-report.ps1"));
        await Assert.That(guard).Contains("'RectEmitterShadowsMatchFiveRayReferenceAcrossUpdateAndRetirement'");
        await Assert.That(guard).Contains("'TransformedRectEmitterShadowsMatchFiveRayReference'");
        await Assert.That(guard).Contains("$expectedCount = 4");
        await Assert.That(guard).Contains("$expectedCount = 54");
        await Assert.That(guard).Contains(
            "$expectedStatus = if ($contract.Skips.Contains($name)) { 'skipped' } else { 'passed' }");
        await Assert.That(guard).Contains("$LogPassedCount -ne $contract.Passed");
        await Assert.That(guard).Contains("$summary.skipped -ne $contract.Skips.Count");
        await Assert.That(guard).Contains("$test.methodName -cne $expectedMethod");
        await Assert.That(guard).Contains("$caseStart -lt $StartedUtc.ToUniversalTime()");
        string fixtures = await File.ReadAllTextAsync(Path.Combine(root, "tests",
            "OpenUsd.Rendering.ConformanceTests", "SilkShadowConformance.Transmission.cs"));
        string testClass = fixtures[fixtures.IndexOf("public sealed class SilkShadowTransmissionConformanceTests",
            StringComparison.Ordinal)..];
        await Assert.That(Regex.Count(testClass, @"\[Arguments\(SilkGraphicsBackend\.D3D12")).IsEqualTo(27);
        await Assert.That(Regex.Count(testClass, @"\[Arguments\(SilkGraphicsBackend\.Vulkan")).IsEqualTo(27);
        foreach (Match method in Regex.Matches(testClass, @"public async Task (?<method>\w+)\("))
        {
            await Assert.That(guard).Contains($"'{method.Groups["method"].Value}'");
        }
    }

    [Test]
    public async Task CameraReceiptGateRunsEveryPlatformAndRetainsVerifiedBackendReceipts()
    {
        string root = FindRepositoryRoot();
        string workflow = await File.ReadAllTextAsync(Path.Combine(root, ".github", "workflows", "render.yml"));
        foreach ((string jobName, string title, string platform) in new[]
        {
            ("windows-wgl", "Windows", "windows"),
            ("linux-presentation", "Linux", "linux"),
            ("macos-arm64", "macOS", "macos"),
        })
        {
            string job = ReadJob(workflow, jobName);
            string step = ReadStep(job, $"Execute required {title} cubic, shadow and camera conformance");
            await Assert.That(step).Contains("./eng/run-silk-cubic-shadow-conformance.ps1 -Configuration Release");
            await Assert.That(job).Contains($"path: artifacts/silk-cubic-shadow-conformance/{platform}");
            await Assert.That(job).Contains($"steps.{platform}-cubic-shadow.outcome == 'failure'");
            if (platform == "macos")
            {
                await Assert.That(step).Contains("-p:OpenUsdRequireMetalShaderLibrary=true");
            }
        }
        string runner = await File.ReadAllTextAsync(Path.Combine(root, "eng", "run-silk-cubic-shadow-conformance.ps1"));
        await Assert.That(runner).Contains("'/*/*/VolumeCameraConformanceTests/CameraIntegrationBackendGate'");
        await Assert.That(runner).Contains("Join-Path (Join-Path $assemblyDirectory 'TestResults') 'volumes'");
        await Assert.That(runner).Contains("-NotBeforeUtc $started");
        await Assert.That(runner).Contains("$source -Algorithm SHA256");
        await Assert.That(runner).Contains("$target -Algorithm SHA256");
        await Assert.That(runner).Contains("cameraReceipts = $cameraReceipts");
        await Assert.That(runner).Contains("Save-SilkCameraFailureEvidence");
        await Assert.That(runner).Contains("-PrimaryFailure $message");
        await Assert.That(runner).Contains("Camera diagnostic retention failed:");
        await Assert.That(runner.IndexOf("$failures.Add($message)", StringComparison.Ordinal))
            .IsLessThan(runner.IndexOf("Save-SilkCameraFailureEvidence", StringComparison.Ordinal));
        string verifier = await File.ReadAllTextAsync(Path.Combine(root, "eng", "assert-volume-camera-evidence.ps1"));
        await Assert.That(verifier).Contains("Join-Path (Join-Path $Root");
        await Assert.That(verifier).Contains("$receipt.status -cne 'passed'");
        await Assert.That(verifier).Contains("$receipt.backend -cne $backend");
        await Assert.That(verifier).Contains("$file.LastWriteTimeUtc -lt $NotBeforeUtc.ToUniversalTime()");
        await Assert.That(verifier).Contains("Compare-Object $expectedCases");
    }

    [Test]
    public async Task CameraReceiptProducerVerifierAndAdversarialFixtureUseTheSameCaseManifest()
    {
        string root = FindRepositoryRoot();
        string producer = await File.ReadAllTextAsync(Path.Combine(root, "tests",
            "OpenUsd.Rendering.ConformanceTests", "VolumeCameraConformanceTests.cs"));
        int start = producer.IndexOf("public async Task CameraIntegrationBackendGate(", StringComparison.Ordinal);
        await Assert.That(start).IsGreaterThanOrEqualTo(0);
        int end = producer.IndexOf("[Test]", start, StringComparison.Ordinal);
        await Assert.That(end).IsGreaterThan(start);
        string gate = producer[start..end];
        const string invocation = @"\bawait\s+run\s*\(";
        const string literalCase = """await\s+run\s*\(\s*"(?<id>[^"]+)"\s*,""";
        const string clipLoop =
            """foreach\s*\(string plane in new\[\]\s*\{(?<planes>[^}]+)\}\)\s*\{\s*""" +
            """await\s+run\s*\(\s*\$"scene-clip-\{plane\}",\s*""" +
            """\(\) => SceneClipPlanesBoundTheIntegratedChord\(plane\)\);\s*\}""";
        const string retirementLoop =
            """foreach\s*\(\(string id,\s*VolumeCameraJointPassConformanceTests\.VolumeCleanupFailure failure\)\s*""" +
            """in new\[\]\s*\{\s*(?<retirementRows>(?:\("[^"]+",\s*""" +
            """VolumeCameraJointPassConformanceTests\.VolumeCleanupFailure\.\w+\),\s*)+)\}\)\s*\{\s*""" +
            """await\s+run\s*\(\s*\$"joint-direct-retirement-\{id\}",\s*\(\) =>\s*[^;]+;\s*""" +
            """foreach\s*\(bool staged in new\[\]\s*\{\s*""" +
            """(?<retirementStages>(?:false|true)(?:\s*,\s*(?:false|true))*)\s*\}\)\s*\{\s*""" +
            """string frame = staged \? "staged" : "retained";\s*""" +
            """await\s+run\s*\(\s*\$"joint-retirement-\{id\}-\{frame\}",\s*\(\) =>\s*[^;]+;\s*\}\s*\}""";
        const string snapshotLoop =
            """foreach\s*\(bool staged in new\[\]\s*\{\s*""" +
            """(?<snapshotStages>(?:false|true)(?:\s*,\s*(?:false|true))*)\s*\}\)\s*\{\s*""" +
            """string frame = staged \? "staged" : "retained";\s*""" +
            """(?:await\s+run\s*\(\s*\$"(?<snapshotCase>joint-[^"]+)-\{frame\}",\s*\(\) =>\s*[^;]+;\s*)+\}""";
        MatchCollection declarations = Regex.Matches(
            gate, $"{literalCase}|{clipLoop}|{retirementLoop}|{snapshotLoop}");
        int parsedCalls = declarations.Sum(declaration => Regex.Count(declaration.Value, invocation));
        await Assert.That(parsedCalls).IsEqualTo(Regex.Count(gate, invocation));
        var producedCases = new List<string>();
        foreach (Match declaration in declarations)
        {
            if (declaration.Groups["id"].Success)
            {
                producedCases.Add(declaration.Groups["id"].Value);
            }
            else if (declaration.Groups["planes"].Success)
            {
                producedCases.AddRange(Regex.Matches(declaration.Groups["planes"].Value, "\"(?<plane>[^\"]+)\"")
                    .Select(match => $"scene-clip-{match.Groups["plane"].Value}"));
            }
            else if (declaration.Groups["retirementRows"].Success)
            {
                await Assert.That(Regex.Count(declaration.Value, invocation)).IsEqualTo(2);
                MatchCollection rows = Regex.Matches(
                    declaration.Groups["retirementRows"].Value, """\("(?<id>[^"]+)",\s*""");
                foreach (Match row in rows)
                {
                    string id = row.Groups["id"].Value;
                    producedCases.Add($"joint-direct-retirement-{id}");
                    foreach (string frame in frames(declaration.Groups["retirementStages"].Value))
                    {
                        producedCases.Add($"joint-retirement-{id}-{frame}");
                    }
                }
            }
            else if (declaration.Groups["snapshotStages"].Success)
            {
                CaptureCollection cases = declaration.Groups["snapshotCase"].Captures;
                await Assert.That(Regex.Count(declaration.Value, invocation)).IsEqualTo(cases.Count);
                foreach (string frame in frames(declaration.Groups["snapshotStages"].Value))
                {
                    foreach (Capture item in cases)
                    {
                        producedCases.Add($"{item.Value}-{frame}");
                    }
                }
            }
            else
            {
                throw new InvalidDataException("Unrecognized camera receipt declaration.");
            }
        }

        static string[] frames(string values) => Regex.Matches(values, @"\b(?:false|true)\b")
            .Select(match => match.Value == "true" ? "staged" : "retained").ToArray();

        string[] produced = producedCases.ToArray();
        string[] expected =
        [
            "analytic-slab-511-side", "analytic-slab-512-side", "analytic-slab-512-oblique",
            "large-scale-inside", "large-scale-threshold", "parallel-outside",
            "camera-inside", "camera-perspective", "camera-near", "camera-far", "camera-enclosing-clip",
            "scaled-field-local", "same-tint-order", "opaque-update-reuse", "transform-refusal-retry",
            "material-disabled-single",
            "camera-far-origin", "camera-nonrigid-view", "camera-micro-outside", "camera-micro-inside",
            "camera-micro-clipped", "perspective-near-small", "perspective-near-one",
            "perspective-near-two-asymmetric", "oblique-off-center-clip",
            "perspective-finite-large-far", "perspective-infinite-far",
            "opaque-one-ulp-before-clear",
            "scene-clip-entry", "scene-clip-exit", "scene-clip-oblique",
            "scene-clip-excluded", "scene-clip-parallel",
            "joint-unequal-tint-reference", "joint-uniform-mixed-clipping",
            "joint-replacement-CpuAdmission", "joint-replacement-GpuAdmission",
            "joint-replacement-AtlasSubmission", "joint-ownership-uniform", "joint-ownership-atlas",
            "joint-zero-opacity-field-limit",
            "joint-missing-asset-refusal", "joint-retained-atlas-source-removal",
            "joint-unsupported-uniform-map", "joint-unsupported-zero-opacity-map", "joint-unsupported-sampled-map",
            "joint-unsupported-density-duplicate", "joint-unsupported-density-composite",
            "joint-dense-unequal-tint-uniform", "joint-dense-unequal-tint-atlas", "joint-workload-refusal-retry",
            "joint-nonfinite-density-scalar", "joint-nonfinite-density-grid",
            "joint-finite-density-scalar", "joint-finite-density-grid",
            "joint-thin-density-scalar-translucent", "joint-thin-density-scalar-opaque",
            "joint-thin-density-grid-translucent", "joint-thin-density-grid-opaque",
            "joint-tint-exposure-scalar-retained", "joint-tint-exposure-scalar-staged",
            "joint-tint-exposure-grid-retained", "joint-tint-exposure-grid-staged",
            "joint-tint-exposure-zero-opacity", "joint-tint-exposure-material-disabled",
            "joint-high-tint-overlap-scalar", "joint-high-tint-overlap-dense-scalar",
            "joint-high-tint-overlap-grid", "joint-high-tint-overlap-dense-grid",
            "joint-high-tint-overlap-1e-37-scalar", "joint-high-tint-overlap-1e-20-scalar",
            "joint-high-tint-overlap-1e-8-scalar", "joint-high-tint-overlap-1e-37-grid",
            "joint-high-tint-overlap-1e-20-grid", "joint-high-tint-overlap-1e-8-grid",
            "joint-high-tint-single", "joint-high-tint-single-half", "joint-high-tint-single-opaque",
            "joint-high-tint-single-reduced-exposure", "joint-high-tint-two", "joint-high-tint-eight",
            "joint-tint-underflowing-weight", "joint-tint-dominant-dark-weight",
            "joint-tint-normal-background", "joint-tint-deep-attenuation",
            "joint-tint-sequential-tiny", "joint-tint-subnormal-exposure",
            "joint-tint-clipped-tiny-depth", "joint-tint-clipped-tiny-overlap",
            "joint-tint-dark-over-bright",
            "joint-signed-background-transmission", "joint-color-format-transform-alpha",
            "joint-signal-subnormal-scale-scalar", "joint-signal-step-underflow-scalar",
            "joint-signal-opacity-product-scalar", "joint-signal-subnormal-scale-grid",
            "joint-signal-step-underflow-grid", "joint-signal-opacity-product-grid",
            "joint-signal-subnormal-sample-grid", "joint-signal-zero-opacity", "joint-signal-material-disabled",
            "joint-signal-retained-resize-scalar", "joint-signal-retained-resize-grid",
            "joint-output-allocation-retained", "joint-output-frame-submission-retained",
            "joint-output-publication-retained", "joint-output-allocation-staged",
            "joint-output-frame-submission-staged", "joint-output-publication-staged",
            "joint-direct-retirement-none", "joint-retirement-none-retained", "joint-retirement-none-staged",
            "joint-direct-retirement-depth", "joint-retirement-depth-retained", "joint-retirement-depth-staged",
            "joint-direct-retirement-color", "joint-retirement-color-retained", "joint-retirement-color-staged",
            "joint-direct-retirement-resources", "joint-retirement-resources-retained",
            "joint-retirement-resources-staged", "joint-direct-retirement-both",
            "joint-retirement-both-retained", "joint-retirement-both-staged",
            "joint-failed-frame-cleanup-retained", "joint-snapshot-rollback-retained",
            "joint-snapshot-budget-refusal-retained", "joint-snapshot-budget-exact-retained",
            "joint-failed-frame-cleanup-staged", "joint-snapshot-rollback-staged",
            "joint-snapshot-budget-refusal-staged", "joint-snapshot-budget-exact-staged",
            "joint-snapshot-budget-reuse", "joint-renderer-disposal-retry"
        ];
        await Assert.That(string.Join('\n', produced)).IsEqualTo(string.Join('\n', expected));
        await Assert.That(produced.Distinct(StringComparer.Ordinal).Count()).IsEqualTo(134);
        foreach ((string file, string variable) in new[]
        {
            ("assert-volume-camera-evidence.ps1", "expectedCases"),
            ("test-silk-cubic-shadow-report.ps1", "cameraCases"),
        })
        {
            string script = await File.ReadAllTextAsync(Path.Combine(root, "eng", file));
            Match manifest = Regex.Match(script, $@"\${variable}\s*=\s*@\((?<items>[^)]*)\)");
            await Assert.That(manifest.Success).IsTrue();
            string[] consumed = Regex.Matches(manifest.Groups["items"].Value, "'(?<id>[^']+)'")
                .Select(match => match.Groups["id"].Value).ToArray();
            await Assert.That(string.Join('\n', consumed)).IsEqualTo(string.Join('\n', produced));
        }
    }

    /// <summary>Matches a job header: two spaces, a name, a colon, nothing else.</summary>
    private static readonly Regex JobHeader = new(
        @"^  (?<name>[A-Za-z0-9_-]+):\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Matches an invocation of a repository script from a run block.</summary>
    private static readonly Regex RepositoryScript = new(
        @"(\./)?eng/[A-Za-z0-9._/-]+\.(ps1|py|sh)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Matches the CTest name filter <c>eng/build-mdl-shim.ps1</c> passes to <c>-R</c>.</summary>
    private static readonly Regex MdlProbeFilter = new(
        @"\$probeFilter = if \(\$MdlSdkRoot\)\s*\{\s*'(?<withSdk>[^']+)'\s*\}"
            + @"\s*else\s*\{\s*'(?<withoutSdk>[^']+)'\s*\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    [Test]
    public async Task SdkPatchHeaderInventoryDistinguishesAllNoninstalledPrivateHeaders()
    {
        string root = FindRepositoryRoot();
        var privateHeaders = new List<string>();
        var publicHeaders = new List<string>();
        foreach (string file in new[] { "openusd-runtime-patches.lock.json", "openusd-storage-admission.lock.json" })
        {
            using JsonDocument pin = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "eng", file)));
            foreach (JsonElement patch in pin.RootElement.GetProperty("patches").EnumerateArray())
            {
                foreach (JsonElement source in patch.GetProperty("files").EnumerateArray())
                {
                    string path = source.GetProperty("path").GetString()!.Replace('\\', '/');
                    if (!path.EndsWith(".h", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    bool installed =
                        !source.TryGetProperty("installedHeader", out JsonElement flag) || flag.GetBoolean();
                    (installed ? publicHeaders : privateHeaders).Add(path);
                }
            }
        }
        await Assert.That(privateHeaders).IsEquivalentTo(
        [
            "pxr/imaging/hdx/unitTestDelegate.h",
            "pxr/imaging/hgiGL/scopedStateHolder.h",
            "pxr/usd/sdf/crateFile.h"
        ]);
        await Assert.That(publicHeaders).Count().IsEqualTo(13);
        await Assert.That(publicHeaders).Contains("pxr/base/arch/fileSystem.h");
        await Assert.That(publicHeaders).Contains("pxr/base/tf/refPtr.h");
        await Assert.That(publicHeaders).Contains("pxr/usd/sdf/listEditor.h");
        await Assert.That(publicHeaders).Contains("pxr/imaging/hd/meshTopology.h");
        await Assert.That(publicHeaders).Contains("pxr/usdImaging/usdImaging/backPlateAPIAdapter.h");
        await Assert.That(publicHeaders).Contains("pxr/usd/sdf/storageAdmission.h");
        await Assert.That(publicHeaders).Contains("pxr/base/tf/smallVector.h");
    }

    [Test]
    public async Task RuntimeSdkPatchIsPinnedAppliedVerifiedAndInvalidatesTheInstallCache()
    {
        string root = FindRepositoryRoot();
        string pinPath = Path.Combine(root, "eng", "openusd-runtime-patches.lock.json");
        string pinHash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(pinPath)));
        using JsonDocument pin = JsonDocument.Parse(await File.ReadAllTextAsync(pinPath));
        using JsonDocument install = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "openusd.install.lock.json")));
        await Assert.That(install.RootElement.GetProperty("openUsd").GetProperty("runtimePatchLockSha256").GetString())
            .IsEqualTo(pinHash);
        string storagePinPath = Path.Combine(root, "eng", "openusd-storage-admission.lock.json");
        await Assert.That(install.RootElement.GetProperty("openUsd")
            .GetProperty("storageAdmissionPatchLockSha256").GetString())
            .IsEqualTo(Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(storagePinPath))));
        await Assert.That(pin.RootElement.GetProperty("sourceCommit").GetString())
            .IsEqualTo(install.RootElement.GetProperty("openUsd").GetProperty("commit").GetString());
        foreach (JsonElement patch in pin.RootElement.GetProperty("patches").EnumerateArray())
        {
            string relative = patch.GetProperty("path").GetString()!.Replace('\\', Path.DirectorySeparatorChar);
            string path = Path.Combine(root, relative);
            await Assert.That(patch.GetProperty("sha256").GetString())
                .IsEqualTo(Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(path))));
        }
        string fetch = await File.ReadAllTextAsync(Path.Combine(root, "eng", "fetch-native.ps1"));
        await Assert.That(fetch).Contains("-SourceRoot $openUsdSource -PatchLockPath $runtimePatchLock");
        await Assert.That(fetch).Contains(
            "$PatchLockPath = (Join-Path $PSScriptRoot 'openusd-storage-admission.lock.json')");
        string build = await File.ReadAllTextAsync(Path.Combine(root, "eng", "build-native.ps1"));
        await Assert.That(build).Contains("$arguments += @('--force', 'USD')");
        await Assert.That(build).Contains("'sdk-runtime-patch-metadata.ps1') -Operation Write");
        await Assert.That(build).Contains(
            "$PatchLockPath = (Join-Path $PSScriptRoot 'openusd-storage-admission.lock.json')");
        await Assert.That(build).Contains("if (-not $runtimeCurrent -or -not $storageCurrent)");
        string metadata = await File.ReadAllTextAsync(Path.Combine(root, "eng", "native-install-metadata.ps1"));
        await Assert.That(metadata).Contains("'sdk-runtime-patch-metadata.ps1') -Operation Verify");
        string native = await File.ReadAllTextAsync(Path.Combine(root, ".github", "workflows", "native.yml"));
        await Assert.That(native).Contains("./eng/test-sdk-runtime-patch-metadata.ps1");
        await Assert.That(native).Contains("./eng/sdk-storage-admission-metadata.ps1");
        string ci = await File.ReadAllTextAsync(Path.Combine(root, ".github", "workflows", "ci.yml"));
        await Assert.That(ci).Contains("-Operation Verify -SdkRoot native/install/linux-x64 -Rid linux-x64");
        await Assert.That(ci).Contains("./eng/sdk-storage-admission-metadata.ps1");
    }

    [Test]
    public async Task EveryJobRunningARepositoryScriptChecksOutTheRepository()
    {
        string root = FindRepositoryRoot();
        List<string> offenders = [];
        int scriptJobs = 0;

        foreach (string workflow in Directory.EnumerateFiles(
            Path.Combine(root, ".github", "workflows"),
            "*.yml"))
        {
            string name = Path.GetFileName(workflow);
            foreach ((string job, string body) in ReadJobs(
                await File.ReadAllTextAsync(workflow)))
            {
                // Jobs that delegate to a reusable workflow have no steps of
                // their own, so the checkout belongs to the callee.
                if (!body.Contains("steps:", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!RepositoryScript.IsMatch(body))
                {
                    continue;
                }

                scriptJobs++;
                if (!body.Contains("actions/checkout@", StringComparison.Ordinal))
                {
                    offenders.Add($"{name}:{job}");
                }
            }
        }

        // Non-vacuity: a parser that stops recognising jobs would report no
        // offenders while checking nothing at all.
        await Assert.That(scriptJobs)
            .IsGreaterThan(4)
            .Because("the workflows must still be parseable into jobs that run eng/ scripts");
        await Assert.That(offenders)
            .IsEmpty()
            .Because(
                "these jobs invoke a repository script without checking the " +
                "repository out, which fails only when the job actually runs: " +
                string.Join(", ", offenders));
    }

    [Test]
    public async Task PackageGatesRunOutsideARelease()
    {
        string root = FindRepositoryRoot();
        string package = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "package.yml"));
        string native = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "native.yml"));

        string triggers = ReadTriggerBlock(package);
        await Assert.That(triggers).IsNotEmpty();

        // workflow_call and workflow_dispatch both require someone to ask. Only
        // a self-firing trigger makes these gates run without a release.
        bool selfFiring =
            triggers.Contains("workflow_run:", StringComparison.Ordinal) ||
            Regex.IsMatch(triggers, @"^\s{2}push:", RegexOptions.Multiline) ||
            Regex.IsMatch(triggers, @"^\s{2}pull_request:", RegexOptions.Multiline);

        await Assert.That(selfFiring)
            .IsTrue()
            .Because(
                "package.yml carries the package-only execution gates; with only " +
                "workflow_call and workflow_dispatch they run once per release, " +
                "which is how three of them shipped having never executed");

        // The workflow_run form names its upstream workflow by title, and a
        // renamed upstream silently never fires.
        Match named = Regex.Match(
            triggers,
            @"workflows:\s*\[\s*'(?<title>[^']+)'\s*\]",
            RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(5));
        if (named.Success)
        {
            Match upstream = Regex.Match(
                native,
                @"^name:\s*(?<title>.+?)\s*$",
                RegexOptions.Multiline | RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(5));
            await Assert.That(upstream.Success).IsTrue();
            await Assert.That(named.Groups["title"].Value)
                .IsEqualTo(upstream.Groups["title"].Value)
                .Because(
                    "package.yml triggers on the native pipeline by title, and a " +
                    "title that no longer matches never fires and never reports why");
        }
    }

    [Test]
    public async Task PackageWorkflowRequiresEverySilkCaptureCaseFromTheLinuxReleaseShape()
    {
        string root = FindRepositoryRoot();
        string workflow = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "package.yml"));
        string triggers = ReadTriggerBlock(workflow);
        foreach (string input in new[]
        {
            "src/OpenUsd/**",
            "src/OpenUsd.Interop/**",
            "src/OpenUsd.Rendering/**",
            "src/OpenUsd.Rendering.Silk*/**",
            "eng/managed-workflow-reports.ps1",
            "eng/run-managed-tests.ps1",
            "eng/shaders/checked/**",
            "tests/OpenUsd.Package.Tests/**",
            "Directory.Build.props",
            "Directory.Packages.props",
            "global.json",
            "version.json"
        })
        {
            await Assert.That(triggers).Contains(input, StringComparison.Ordinal);
        }

        string job = ReadJob(workflow, "package-execution");
        string step = ReadStep(job, "Execute required Silk capture package surface");
        string captureCondition = step.Split('\n')
            .Single(line => line.StartsWith("        if:", StringComparison.Ordinal)).Trim();
        await Assert.That(captureCondition).IsEqualTo("if: runner.os == 'Linux'");
        await Assert.That(step).DoesNotContain("steps.native-ready.outputs.ready", StringComparison.Ordinal);
        string buildCondition = ReadStep(job, "Build package tests").Split('\n')
            .Single(line => line.StartsWith("        if:", StringComparison.Ordinal)).Trim();
        await Assert.That(buildCondition)
            .IsEqualTo("if: steps.native-ready.outputs.ready == 'true' || runner.os == 'Linux'");
        string command = ReadRunCommand(step);
        foreach (string required in new[]
        {
            "'OpenUsd.Interop', 'OpenUsd', 'OpenUsd.Rendering', 'OpenUsd.Rendering.Silk'",
            "-p:PublicRelease=true",
            "OPENUSD_SILK_HDR_PACKAGE",
            "OPENUSD_SILK_DEPTH_PACKAGE",
            "OPENUSD_SILK_GPU_HDR_PACKAGE",
            "PackedHdrCaptureCarriesReviewedSurfaceDefaultsAndXmlForEveryProductionFramework",
            "PackageOnlyConsumerCompilesEveryHdrOverloadWithNullableTrimAndAotAnalysis",
            "PackedDepthCaptureExposesTheReviewedSurfaceForEveryProductionFramework",
            "PackedGpuHdrDocumentsCompletedFrameOnlyFailureAndUnchangedPixelQuota",
            "Invoke-ManagedWorkflowScenario",
            "-RequireNoSkips $true",
            "'--treenode-filter', \"/*/*/$($case.Class)/$($case.Method)\"",
            "$result.passed -ne 1",
            "$tests[0].status -cne 'passed'",
            "$tests[0].methodName -cne $case.Method",
            "$report.publicationGeneration",
            "$caseStart.UtcDateTime -lt $started",
            "$caseEnd.UtcDateTime -gt $finished",
            "git rev-parse HEAD",
            "git status --porcelain --untracked-files=all",
            "$repository.Attribute('commit').Value -cne $source",
            "Get-FileHash",
            "receipt.json"
        })
        {
            await Assert.That(command).Contains(required, StringComparison.Ordinal);
        }
        int packIndex = command.IndexOf("& dotnet pack", StringComparison.Ordinal);
        int runIndex = command.IndexOf("Invoke-ManagedWorkflowScenario", StringComparison.Ordinal);
        const string checkoutStatus = "git status --porcelain --untracked-files=all";
        int initialStatusIndex = command.IndexOf(checkoutStatus, StringComparison.Ordinal);
        int finalStatusIndex = command.LastIndexOf(checkoutStatus, StringComparison.Ordinal);
        await Assert.That(packIndex).IsGreaterThanOrEqualTo(0);
        await Assert.That(runIndex).IsGreaterThan(packIndex);
        await Assert.That(initialStatusIndex).IsGreaterThanOrEqualTo(0);
        await Assert.That(initialStatusIndex).IsLessThan(packIndex);
        await Assert.That(finalStatusIndex).IsGreaterThan(runIndex);
        await Assert.That(ReadStep(job, "Upload package test results"))
            .Contains("artifacts/silk-capture-package", StringComparison.Ordinal);
    }

    [Test]
    public async Task NuGetPromotionExpectsSymbolsOnlyWherePackingProducesThem()
    {
        string root = FindRepositoryRoot();
        string nuget = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "nuget.yml"));

        await Assert.That(nuget)
            .Contains("-ListSymbolPublished", StringComparison.Ordinal)
            .Because(
                "twelve runtime packaging projects set IncludeSymbols=false, so demanding a " +
                "snupkg for every published id would throw on every promotion");

        string pack = await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "pack-packages.ps1"));
        await Assert.That(pack)
            .Contains("<IncludeSymbols>", StringComparison.Ordinal)
            .Because(
                "the symbol set must be derived from each project rather than restated, " +
                "or it drifts the moment a project changes");
    }

    [Test]
    public async Task NuGetPromotionStagesSymbolsFromReleaseArtifacts()
    {
        string root = FindRepositoryRoot();
        string nuget = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "nuget.yml"));
        string release = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "release.yml"));

        string promote = ReadJob(nuget, "promote");
        await Assert.That(nuget)
            .Contains("actions: read", StringComparison.Ordinal)
            .Because("nuget.yml must read release artifacts to recover snupkg files");
        await Assert.That(nuget)
            .Contains("release_run_id:", StringComparison.Ordinal)
            .Because("manual promotion needs an override when the tag run cannot be inferred");
        await Assert.That(nuget)
            .Contains("dry_run:", StringComparison.Ordinal)
            .Because("new promotion plumbing needs a way to exercise downloads and symbol staging safely");
        await Assert.That(promote)
            .Contains("release.yml/runs", StringComparison.Ordinal)
            .Because("symbols are stored on the tag release run, not in the GitHub feed");
        await Assert.That(promote)
            .Contains("name: openusd-published-nupkgs", StringComparison.Ordinal)
            .Because("the published release artifact is where snupkg files survive packing");

        string stageSymbols = ReadStep(promote, "Stage symbol packages for nuget.org");
        await Assert.That(stageSymbols)
            .Contains("Get-ChildItem release-artifacts/nupkg -Filter '*.snupkg'", StringComparison.Ordinal)
            .Because("promotion must stage symbols from release artifacts before pushing");
        await Assert.That(stageSymbols)
            .Contains("Copy-Item", StringComparison.Ordinal)
            .Because("each snupkg must be copied beside its matching nupkg");
        await Assert.That(stageSymbols)
            .Contains("openusd.0.6.0-alpha.snupkg 404", StringComparison.Ordinal)
            .Because("the workflow should explain the concrete symbol-publish regression");

        string push = ReadStep(promote, "Push to nuget.org");
        await Assert.That(push)
            .Contains("dotnet nuget push \"artifacts/*.nupkg\"", StringComparison.Ordinal)
            .Because("the nupkg bytes still come from the GitHub Packages feed");
        await Assert.That(push)
            .Contains("github.event.inputs.dry_run != 'true'", StringComparison.Ordinal)
            .Because("dry-run promotion must validate package and symbol staging without publishing");
        await Assert.That(push)
            .DoesNotContain("--no-symbols", StringComparison.Ordinal)
            .Because("dotnet nuget push uploads an adjacent snupkg unless this option disables it");

        string dryRun = ReadStep(promote, "Dry-run result");
        await Assert.That(dryRun)
            .Contains("github.event.inputs.dry_run == 'true'", StringComparison.Ordinal)
            .Because("dry-run promotion must stop after validating staging");
        await Assert.That(dryRun)
            .Contains("Skipping NuGet/login and dotnet nuget push", StringComparison.Ordinal)
            .Because("the dry-run log must make clear that no one-way publish happened");

        string uploadPublished = ReadStep(ReadJob(release, "publish"), "Upload the published packages");
        await Assert.That(uploadPublished)
            .Contains("path: artifacts/nupkg", StringComparison.Ordinal)
            .Because("release artifacts must include both nupkg and snupkg files from pack");
        await Assert.That(uploadPublished)
            .DoesNotContain("*.nupkg", StringComparison.Ordinal)
            .Because("the release artifact must not filter out the adjacent snupkg files");
    }

    [Test]
    public async Task NuGetPromotionRequiresTheCompleteGitHubFeedPackageSet()
    {
        string root = FindRepositoryRoot();
        string nuget = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "nuget.yml"));

        string promote = ReadJob(nuget, "promote");
        string resolve = ReadStep(promote, "Resolve and download packages from the GitHub feed");
        await Assert.That(resolve)
            .Contains("./eng/pack-packages.ps1 -ListPublished", StringComparison.Ordinal)
            .Because(
                "the feed probe candidates must come from the release package source of truth, " +
                "not a second hard-coded list that omits newly published packages");
        await Assert.That(resolve)
            .Contains("mapfile -t CANDIDATES", StringComparison.Ordinal)
            .Because("every published package id must be probed on the GitHub feed");
        await Assert.That(resolve)
            .DoesNotContain("OpenUsd.Runtime.Physics.linux-x64", StringComparison.Ordinal)
            .Because("individual package ids must not be restated in the promotion workflow");

        string completeSet = ReadStep(promote, "Require complete GitHub-feed package set");
        await Assert.That(completeSet)
            .Contains("-ListPublished", StringComparison.Ordinal)
            .Because(
                "nuget.org promotion must compare downloaded packages with the release published set, " +
                "not just push whatever subset happened to exist on the GitHub feed");
        await Assert.That(completeSet)
            .Contains("StringComparer]::OrdinalIgnoreCase", StringComparison.Ordinal)
            .Because("GitHub flat-container downloads are lowercase, but project package ids are not");
        await Assert.That(completeSet)
            .Contains("Missing: $($missing -join ', ')", StringComparison.Ordinal)
            .Because("a partial GitHub-feed publish must fail before obtaining a nuget.org token");
        await Assert.That(completeSet)
            .Contains("Unexpected: $($unexpected -join ', ')", StringComparison.Ordinal)
            .Because("promotion must not silently publish bytes outside the declared package set");
    }

    [Test]
    public async Task PublishAndNuGetPromotionRequireSuccessfulReleaseAggregate()
    {
        string root = FindRepositoryRoot();
        string release = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "release.yml"));
        string nuget = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "nuget.yml"));

        string aggregate = ReadJob(release, "aggregate");
        await Assert.That(aggregate)
            .Contains(
                "needs: [ ci, shaders, native, performance, packages, render ]",
                StringComparison.Ordinal)
            .Because("the release evidence must include every quality gate that can fail the release");
        await Assert.That(aggregate)
            .Contains("name: release-gate-${{ github.run_id }}", StringComparison.Ordinal)
            .Because("nuget.yml downloads this artifact before irreversible promotion");
        await Assert.That(aggregate)
            .Contains("Require every release gate", StringComparison.Ordinal)
            .Because("the aggregate must still fail the release run when any gate is red");

        string publish = ReadJob(release, "publish");
        await Assert.That(publish)
            .Contains("needs: [ pack, aggregate ]", StringComparison.Ordinal)
            .Because("package publication must wait for both packed bytes and aggregate release evidence");
        await Assert.That(publish)
            .DoesNotContain("viewer-distribution", StringComparison.Ordinal)
            .Because("the known-failing macOS Viewer bundle leg must not block package publication");

        string promote = ReadJob(nuget, "promote");
        string downloadEvidence = ReadStep(promote, "Download release gate evidence");
        await Assert.That(downloadEvidence)
            .Contains("name: release-gate-${{ steps.resolve.outputs.release-run-id }}", StringComparison.Ordinal)
            .Because("promotion must inspect the aggregate evidence for the selected release run");

        string requireEvidence = ReadStep(promote, "Require successful release gate evidence");
        await Assert.That(requireEvidence)
            .Contains(
                "nuget.org promotion requires a fully successful release gate",
                StringComparison.Ordinal)
            .Because("a red render or performance gate must stop before NuGet/login mints a token");
        await Assert.That(requireEvidence)
            .Contains("refs/tags/v${{ steps.resolve.outputs.version }}", StringComparison.Ordinal)
            .Because("an override release_run_id must match the version being promoted");

        int evidenceIndex = promote.IndexOf(
            "      - name: Require successful release gate evidence",
            StringComparison.Ordinal);
        int loginIndex = promote.IndexOf("      - name: NuGet login", StringComparison.Ordinal);
        await Assert.That(evidenceIndex).IsGreaterThanOrEqualTo(0);
        await Assert.That(loginIndex).IsGreaterThan(evidenceIndex)
            .Because("the irreversible promotion path must be blocked before trusted publishing starts");
    }

    [Test]
    public async Task SymbolPublishedListMatchesProjectIncludeSymbols()
    {
        string root = FindRepositoryRoot();
        string[] published = await RunPowerShellLinesAsync(
            root,
            "./eng/pack-packages.ps1",
            "-ListPublished");
        string[] symbolPublished = await RunPowerShellLinesAsync(
            root,
            "./eng/pack-packages.ps1",
            "-ListSymbolPublished");

        HashSet<string> actual = new(symbolPublished, StringComparer.Ordinal);
        List<string> expected = [];
        foreach (string id in published)
        {
            string projectName = id == "OpenUsd.Mcp.Tool"
                ? "OpenUsd.Mcp"
                : id;
            string projectPath = Path.Combine(
                root,
                "src",
                projectName,
                $"{projectName}.csproj");
            string project = await File.ReadAllTextAsync(projectPath);
            bool includesSymbols = Regex.IsMatch(
                project,
                @"<IncludeSymbols>\s*true\s*</IncludeSymbols>",
                RegexOptions.CultureInvariant);
            bool suppressesSymbols = !includesSymbols && (Regex.IsMatch(
                    project,
                    @"<IncludeSymbols>\s*false\s*</IncludeSymbols>",
                    RegexOptions.CultureInvariant) ||
                Regex.IsMatch(
                    project,
                    @"<IsApplicationProject>\s*true\s*</IsApplicationProject>",
                    RegexOptions.CultureInvariant));
            if (!suppressesSymbols)
            {
                expected.Add(id);
            }
        }

        await Assert.That(symbolPublished.Length)
            .IsEqualTo(actual.Count)
            .Because("-ListSymbolPublished must not emit duplicate package ids");
        await Assert.That(actual)
            .IsEquivalentTo(expected)
            .Because("-ListSymbolPublished must match the MSBuild conditions that govern snupkg production");

        // Ground truth, not a restatement of the script. Applications have no symbols
        // by default, but an explicit IncludeSymbols=true opts a package back in. Missing
        // that distinction made the 0.7.0-alpha promotion demand an OpenUsd.Viewer
        // symbol package that packing never produced.
        await Assert.That(actual).DoesNotContain("OpenUsd.Viewer");
        foreach (string id in symbolPublished)
        {
            string projectName = id == "OpenUsd.Mcp.Tool"
                ? "OpenUsd.Mcp"
                : id;
            string project = await File.ReadAllTextAsync(
                Path.Combine(root, "src", projectName, $"{projectName}.csproj"));
            if (id == "OpenUsd.Mcp.Tool")
            {
                await Assert.That(Regex.IsMatch(
                        project,
                        @"<IncludeSymbols>\s*true\s*</IncludeSymbols>",
                        RegexOptions.CultureInvariant))
                    .IsTrue()
                    .Because("the application-classified MCP tool opts into portable symbols");
                continue;
            }
            await Assert.That(Regex.IsMatch(
                    project,
                    @"<IsApplicationProject>\s*true\s*</IsApplicationProject>",
                    RegexOptions.CultureInvariant))
                .IsFalse()
                .Because($"{id} is expected to emit a snupkg, so it must be a production library");
        }
    }

    [Test]
    public async Task ReleasePublishesTheGeneratedSbom()
    {
        string root = FindRepositoryRoot();
        string ci = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "ci.yml"));
        string release = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "release.yml"));
        string generator = await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "generate-sbom.py"));

        await Assert.That(ci)
            .Contains("./eng/check-sbom.ps1", StringComparison.Ordinal)
            .Because("the checked SBOM must fail CI when pinned dependency inputs change");
        string ciTriggers = ReadTriggerBlock(ci);
        await Assert.That(ciTriggers)
            .Contains("push:", StringComparison.Ordinal)
            .Because("SBOM drift from a version bump must fail on the bump push, not first in release.yml");
        await Assert.That(ciTriggers)
            .Contains("pull_request:", StringComparison.Ordinal)
            .Because("SBOM drift from a version bump must fail before merge when the bump is reviewed");
        await Assert.That(ciTriggers)
            .DoesNotContain("paths:", StringComparison.Ordinal)
            .Because("version.json changes must not be path-filtered away from the SBOM drift check");

        foreach (string pinnedInput in new[]
        {
            "eng/openusd.install.lock.json",
            "eng/cesium.lock.json",
            "eng/physx.lock.json",
            "eng/shaders/toolchain.lock.json",
            "global.json",
            "Directory.Packages.props",
            "eng/pack-packages.ps1",
            "eng/publish-viewer-bundle.ps1",
            "eng/sbom/cesium-vcpkg-components.lock.json",
        })
        {
            await Assert.That(generator)
                .Contains(pinnedInput, StringComparison.Ordinal)
                .Because($"{pinnedInput} contributes to the release SBOM and its drift hash");
        }

        string publish = ReadJob(release, "publish");
        await Assert.That(publish)
            .Contains("contents: write", StringComparison.Ordinal)
            .Because("publishing the SBOM as a GitHub release asset requires contents: write");

        string generate = ReadStep(publish, "Generate release SBOM");
        await Assert.That(generate)
            .Contains("eng/generate-sbom.py", StringComparison.Ordinal)
            .Because("the release must generate from pinned inputs rather than uploading a stale file");
        await Assert.That(generate)
            .Contains("--validate", StringComparison.Ordinal)
            .Because("a generated SBOM must be validated before it is published");

        string uploadArtifact = ReadStep(publish, "Upload the release SBOM artifact");
        await Assert.That(uploadArtifact)
            .Contains("openusd-release.cdx.json", StringComparison.Ordinal)
            .Because("the workflow artifact keeps the SBOM tied to the release run evidence");

        string uploadRelease = ReadStep(publish, "Upload the SBOM to the GitHub release");
        await Assert.That(uploadRelease)
            .Contains("gh release upload", StringComparison.Ordinal)
            .Because("the GitHub release asset is the durable home beside the published artifacts");
        await Assert.That(uploadRelease)
            .Contains("openusd-release.cdx.json", StringComparison.Ordinal)
            .Because("supply-chain scanners need the standardized CycloneDX JSON asset");
    }

    [Test]
    public async Task ReleaseSbomUploadEnsuresGitHubReleaseExists()
    {
        string root = FindRepositoryRoot();
        string release = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "release.yml"));
        string publish = ReadJob(release, "publish");

        string ensureRelease = ReadStep(publish, "Ensure GitHub release exists for SBOM");
        string uploadRelease = ReadStep(publish, "Upload the SBOM to the GitHub release");
        await Assert.That(ensureRelease)
            .Contains("gh release view \"$tag\"", StringComparison.Ordinal)
            .Because("tag releases must tolerate a manually created draft or published release");
        await Assert.That(ensureRelease)
            .Contains("gh release create \"$tag\"", StringComparison.Ordinal)
            .Because("gh release upload cannot create a missing release");
        await Assert.That(ensureRelease)
            .Contains("--draft", StringComparison.Ordinal)
            .Because("the workflow should attach artifacts without publishing hand-curated notes");
        await Assert.That(ensureRelease)
            .DoesNotContain("--generate-notes", StringComparison.Ordinal)
            .Because("release notes are curated manually after the workflow attaches artifacts");
        await Assert.That(ensureRelease)
            .Contains("Release notes are curated manually", StringComparison.Ordinal)
            .Because("an automatically created draft must say why its notes are placeholders");
        await Assert.That(uploadRelease)
            .Contains("--clobber", StringComparison.Ordinal)
            .Because("rerunning the same tag must replace the SBOM asset instead of failing");

        int ensureIndex = publish.IndexOf(
            "Ensure GitHub release exists for SBOM",
            StringComparison.Ordinal);
        int uploadIndex = publish.IndexOf(
            "Upload the SBOM to the GitHub release",
            StringComparison.Ordinal);
        int pushIndex = publish.IndexOf(
            "Push to the GitHub Packages NuGet feed",
            StringComparison.Ordinal);
        await Assert.That(ensureIndex)
            .IsGreaterThanOrEqualTo(0)
            .Because("the publish job must contain the release-existence guard");
        await Assert.That(uploadIndex)
            .IsGreaterThan(ensureIndex)
            .Because("the release must be created or observed before uploading the SBOM asset");
        await Assert.That(uploadIndex)
            .IsLessThan(pushIndex)
            .Because("SBOM attachment failures should happen before the irreversible package push");
    }

    [Test]
    public async Task CheckedReleaseSbomVersionMatchesVersionJson()
    {
        string root = FindRepositoryRoot();
        using JsonDocument version = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(root, "version.json")));
        string expectedVersion = version
            .RootElement
            .GetProperty("version")
            .GetString()!;
        using JsonDocument sbom = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "sbom", "openusd-release.cdx.json")));

        JsonElement metadataComponent = sbom.RootElement
            .GetProperty("metadata")
            .GetProperty("component");
        await Assert.That(metadataComponent.GetProperty("version").GetString())
            .IsEqualTo(expectedVersion)
            .Because("the root release SBOM component is version-coupled to version.json");
        await Assert.That(metadataComponent.GetProperty("purl").GetString())
            .IsEqualTo($"pkg:nuget/OpenUsd@{expectedVersion}")
            .Because("the root release SBOM purl is version-coupled to version.json");

        string[] published = await RunPowerShellLinesAsync(
            root,
            "./eng/pack-packages.ps1",
            "-ListPublished");
        List<string> releasePackageComponents = [];
        foreach (JsonElement component in sbom.RootElement.GetProperty("components").EnumerateArray())
        {
            if (!HasProperty(component, "openusd:release-artifact", "nupkg"))
            {
                continue;
            }

            string name = component.GetProperty("name").GetString()!;
            releasePackageComponents.Add(name);
            await Assert.That(component.GetProperty("version").GetString())
                .IsEqualTo(expectedVersion)
                .Because($"{name} is a published package component in the release SBOM");
            await Assert.That(component.GetProperty("purl").GetString())
                .IsEqualTo($"pkg:nuget/{name}@{expectedVersion}")
                .Because($"{name} purl must track version.json");
        }

        await Assert.That(releasePackageComponents)
            .IsEquivalentTo(published)
            .Because("every published package component must be checked for version drift");
    }

    /// <summary>
    /// Pins how the release SBOM describes PhysX: what is redistributed, under which licence, and
    /// what is only ever a build input.
    /// </summary>
    /// <remarks>
    /// The SBOM said the PhysX shim was "built in native CI but not published as a release
    /// artifact" long after the simulation SDK started being statically linked into published
    /// runtime packages, which is the kind of stale scope string a downstream licence review reads
    /// as fact.
    ///
    /// The GPU and device modules are the opposite case. The vcpkg port really does download them
    /// on every physics build, so omitting them would describe a build that never happened, but
    /// they are packman blobs under NVIDIA proprietary terms and no package contains one. They are
    /// therefore recorded as non-redistributed inputs, and a CycloneDX <c>license.id</c> is refused
    /// for them because a LicenseRef- value is not an SPDX identifier.
    /// </remarks>
    [Test]
    public async Task ReleaseSbomDescribesPhysXScopeAndLicensesTruthfully()
    {
        string root = FindRepositoryRoot();
        using JsonDocument sbom = JsonDocument.Parse(await File.ReadAllBytesAsync(
            Path.Combine(root, "eng", "sbom", "openusd-release.cdx.json")));

        // Grouped rather than keyed directly: several native dependencies legitimately appear more
        // than once because they are pinned per platform.
        Dictionary<string, JsonElement[]> components = sbom.RootElement
            .GetProperty("components")
            .EnumerateArray()
            .GroupBy(
                component => component.GetProperty("name").GetString()!,
                StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);

        // The root scope is asserted as well as the component scope. Both statements describe the
        // same redistribution status, and the root one is what an auditor reads first, so a
        // component that says "statically linked into the published packages" underneath a root
        // that still says "optional native CI input" is worse than either alone.
        JsonElement metadataProperties = sbom.RootElement
            .GetProperty("metadata")
            .GetProperty("properties");
        string rootScope = metadataProperties
            .EnumerateArray()
            .Where(property => property.GetProperty("name").GetString() == "openusd:scope")
            .Select(property => property.GetProperty("value").GetString() ?? string.Empty)
            .Single();
        await Assert.That(rootScope)
            .Contains("statically linked into the published", StringComparison.Ordinal)
            .Because("the release scope has to name the packages PhysX actually ships inside");
        await Assert.That(rootScope)
            .DoesNotContain("optional native CI input", StringComparison.Ordinal)
            .Because("that scope stopped being true when the physics packages started shipping");

        await Assert.That(components).ContainsKey("PhysX");
        JsonElement physx = components["PhysX"].Single();
        await Assert.That(ReadSbomProperty(physx, "openusd:release-scope"))
            .Contains("statically linked into the published", StringComparison.Ordinal)
            .Because("the simulation SDK is shipped inside the physics runtime packages");
        await Assert.That(ReadSbomProperty(physx, "openusd:release-scope"))
            .DoesNotContain("not published", StringComparison.Ordinal)
            .Because("that scope stopped being true when the physics packages started shipping");
        await Assert.That(ReadSbomProperty(physx, "openusd:release-rids"))
            .IsEqualTo("win-x64,linux-x64")
            .Because("the pinned vcpkg PhysX port supports no other RID this project ships");
        await Assert.That(
            physx.GetProperty("licenses")[0].GetProperty("license").GetProperty("id").GetString())
            .IsEqualTo("BSD-3-Clause");

        foreach (string module in new[] { "PhysXGpu_64", "PhysXDevice64" })
        {
            await Assert.That(components).ContainsKey(module);
            JsonElement gpu = components[module].Single();
            await Assert.That(ReadSbomProperty(gpu, "openusd:redistributed"))
                .IsEqualTo("false")
                .Because($"{module} is an NVIDIA proprietary blob this project may not ship");
            await Assert.That(ReadSbomProperty(gpu, "openusd:release-scope"))
                .Contains("never redistributed", StringComparison.Ordinal);

            JsonElement license = gpu.GetProperty("licenses")[0].GetProperty("license");
            await Assert.That(license.TryGetProperty("id", out _))
                .IsFalse()
                .Because("LicenseRef-NvidiaProprietary is not an SPDX identifier");
            await Assert.That(license.GetProperty("name").GetString())
                .IsEqualTo("LicenseRef-NvidiaProprietary");

            // A build input is never a release artifact. The two are distinguished by exactly this
            // property everywhere else in the document.
            await Assert.That(ReadSbomProperty(gpu, "openusd:release-artifact"))
                .IsNull()
                .Because($"{module} must never be recorded as a released component");
        }
    }

    private static string? ReadSbomProperty(JsonElement component, string name)
    {
        if (!component.TryGetProperty("properties", out JsonElement properties))
        {
            return null;
        }
        foreach (JsonElement property in properties.EnumerateArray())
        {
            if (string.Equals(
                property.GetProperty("name").GetString(),
                name,
                StringComparison.Ordinal))
            {
                return property.GetProperty("value").GetString();
            }
        }
        return null;
    }

    [Test]
    public async Task ReleaseSbomCheckIsHermeticAndNormalizesLineEndings()
    {
        string root = FindRepositoryRoot();
        string generator = await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "generate-sbom.py"));
        string check = await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "check-sbom.ps1"));

        await Assert.That(generator)
            .Contains("content.replace(b\"\\r\\n\", b\"\\n\")", StringComparison.Ordinal)
            .Because(
                "SBOM input hashes must be LF-normalised so a CRLF checkout does not make the " +
                "checked SBOM appear stale on Linux");
        await Assert.That(generator)
            .Contains("load_vcpkg_components(vcpkg_components, cesium)", StringComparison.Ordinal)
            .Because("normal SBOM generation must consume committed vcpkg component data");
        await Assert.That(generator)
            .Contains("if args.refresh_vcpkg:", StringComparison.Ordinal)
            .Because("network refresh of vcpkg metadata must be an explicit update mode");
        await Assert.That(check)
            .DoesNotContain("--refresh-vcpkg", StringComparison.Ordinal)
            .Because("the CI drift check must be hermetic and must not fetch vcpkg manifests live");
    }


    [Test]
    public async Task ReleaseSbomGenerationIsByteStableAndPortable()
    {
        string root = FindRepositoryRoot();
        string work = Path.Combine(root, "artifacts", "sbom-determinism-tests");
        Directory.CreateDirectory(work);
        string first = Path.Combine(work, "first.cdx.json");
        string second = Path.Combine(work, "second.cdx.json");

        await RunPythonAsync(
            root,
            Path.Combine(root, "eng", "generate-sbom.py"),
            "--output",
            first);
        await RunPythonAsync(
            root,
            Path.Combine(root, "eng", "generate-sbom.py"),
            "--output",
            second);

        byte[] firstBytes = await File.ReadAllBytesAsync(first);
        byte[] secondBytes = await File.ReadAllBytesAsync(second);
        await Assert.That(secondBytes.SequenceEqual(firstBytes))
            .IsTrue()
            .Because("SBOM generation must be byte-for-byte stable within one checkout");

        using JsonDocument document = JsonDocument.Parse(firstBytes);
        await Assert.That(document.RootElement.GetProperty("metadata").TryGetProperty("timestamp", out _))
            .IsFalse()
            .Because("even a fixed timestamp creates an unnecessary portability hazard");

        foreach ((string location, string value) in EnumerateSbomPortableValues(document.RootElement))
        {
            await Assert.That(value)
                .DoesNotContain("\\", StringComparison.Ordinal)
                .Because($"{location} must not contain Windows path separators");
            await Assert.That(Regex.IsMatch(value, @"(^/|^[A-Za-z]:[\\/])", RegexOptions.CultureInvariant))
                .IsFalse()
                .Because($"{location} must not contain an absolute filesystem path");
        }
    }


    [Test]
    public async Task NativeWorkflowPathFiltersExcludeValidationOnlyInputs()
    {
        string root = FindRepositoryRoot();
        string native = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "native.yml"));
        string ci = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "ci.yml"));
        string triggers = ReadTriggerBlock(native);
        await Assert.That(triggers).IsNotEmpty();

        foreach (string path in new[]
        {
            "'eng/test-linux-native-prerequisites.ps1'",
            "'eng/test-render-native-archive.ps1'",
            "'eng/run-native-probe.ps1'",
            "'eng/run-silk-probe.ps1'",
        })
        {
            await Assert.That(triggers)
                .DoesNotContain(path, StringComparison.Ordinal)
                .Because(
                    $"{path} is exercised by a cheaper self-firing workflow " +
                    "or is a workflow contract test, so it must not starve " +
                    "the serialized native archive queue");
        }

        foreach (string path in new[]
        {
            "'eng/openusd.lock.json'",
            "'eng/openusd.install.lock.json'",
            "'eng/fetch-native.ps1'",
            "'eng/build-native.ps1'",
            "'eng/build-vulkan-sdk.ps1'",
            "'eng/check-linux-native-prerequisites.ps1'",
            "'eng/native-install-metadata.ps1'",
            "'eng/prepare-render-native.ps1'",
            "'eng/create-native-archive.ps1'",
            "'eng/run-native-fuzz.ps1'",
            "'eng/native-fuzz-lsan.supp'",
            "'eng/physx.lock.json'",
            "'eng/fetch-physx-native.ps1'",
            "'eng/build-physx-native.ps1'",
            "'eng/build-physx-shim.ps1'",
            "'eng/run-native-managed-tests.ps1'",
            "'eng/run-managed-tests.ps1'",
            "'eng/run-bounded-process.ps1'",
            "'eng/BoundedWindowsProcess.cs'",
            "'Directory.Packages.props'",
            "'src/OpenUsd.Mcp/**'",
            "'tests/OpenUsd.Mcp.Tests/**'",
            "'eng/mdl.lock.json'",
            "'eng/fetch-mdl-sdk.ps1'",
            "'eng/build-mdl-shim.ps1'",
            "'native/**'",
            "'test-assets/fuzz-seeds/**'",
            "'test-assets/omniverse/mdl-only-omnipbr.usda'",
        })
        {
            // A path filter that names an input in only one of the two blocks is
            // the failure this counts rather than contains: the pipeline would
            // still fire on push while a pull request touching the same input
            // merged with no native evidence at all.
            int occurrences = triggers.Split(path, StringSplitOptions.None).Length - 1;
            await Assert.That(occurrences)
                .IsEqualTo(2)
                .Because(
                    $"{path} can change archive bytes, archive-only validation " +
                    "that no other workflow exercises, the archive sidecar, " +
                    "or the cache key that downstream workflows restore, so it " +
                    "must appear in both the push and pull_request filters");
        }

        await Assert.That(native)
            .Contains("./eng/build-mdl-shim.ps1", StringComparison.Ordinal)
            .Because(
                "the optional MDL adapter build is the only place the distillation " +
                "half of the MDL slice is proven, so its inputs must trigger the " +
                "workflow that runs it");
        await Assert.That(native)
            .Contains("./eng/test-linux-native-prerequisites.ps1", StringComparison.Ordinal)
            .Because("the Linux prerequisite contract still has to run when native.yml runs");
        await Assert.That(native)
            .Contains("./eng/check-linux-native-prerequisites.ps1", StringComparison.Ordinal)
            .Because("the Linux prerequisite preflight still has to run when native.yml runs");

        string ciBuild = ReadJob(ci, "build-test");
        foreach (string script in new[]
        {
            "./eng/test-linux-native-prerequisites.ps1",
            "./eng/test-render-native-archive.ps1",
        })
        {
            await Assert.That(ciBuild)
                .Contains(script, StringComparison.Ordinal)
                .Because(
                    $"{script} no longer triggers native.yml, so ordinary " +
                    "push CI must execute it before release-only workflows do");
        }
    }

    [Test]
    public async Task WindowsNativePipelineRunsBoundedPhysicsEnabledMcpIntegration()
    {
        string root = FindRepositoryRoot();
        string native = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "native.yml"));

        int physxStep = native.IndexOf(
            "- name: Build and test optional PhysX shim",
            StringComparison.Ordinal);
        int mcpStep = native.IndexOf(
            "- name: Run Windows native MCP integration",
            StringComparison.Ordinal);
        await Assert.That(physxStep)
            .IsGreaterThan(0)
            .Because("the native MCP recording suite requires the optional PhysX runtime");
        await Assert.That(mcpStep)
            .IsGreaterThan(physxStep)
            .Because("the MCP suite must run only after the current-source PhysX shim is built");

        int nextStep = native.IndexOf("\n      - name:", mcpStep + 1, StringComparison.Ordinal);
        string mcpStepBody = native[mcpStep..(nextStep < 0 ? native.Length : nextStep)];
        foreach (string requirement in new[]
        {
            "OPENUSD_PHYSICS_RECORDING_REQUIRED: '1'",
            "OPENUSD_RENDER_PRODUCT_EXECUTION_REQUIRED: '1'",
            "tests\\OpenUsd.Mcp.Tests\\OpenUsd.Mcp.Tests.csproj",
            "dotnet build $testProject --configuration Release --framework net10.0",
            "eng\\run-native-managed-tests.ps1",
            "-MinimumExpectedTests",
            "'278'",
            "-MaximumCommitBytes 3221225472",
            "-MaximumWorkingSetBytes 3221225472",
            "-TimeoutSeconds 900",
        })
        {
            await Assert.That(mcpStepBody)
                .Contains(requirement, StringComparison.Ordinal)
                .Because($"native MCP acceptance must retain {requirement}");
        }
        await Assert.That(native)
            .Contains("- name: Upload native MCP integration evidence", StringComparison.Ordinal)
            .Because("the native MCP run must retain its bounded-process and test-report evidence");
    }


    [Test]
    public async Task NativeWorkflowFiresWhenTheMdlOnlyProbeFixtureChanges()
    {
        string root = FindRepositoryRoot();
        string fixture = Path.Combine(
            root, "test-assets", "omniverse", "mdl-only-omnipbr.usda");

        await Assert.That(File.Exists(fixture))
            .IsTrue()
            .Because(
                "the MDL-only surface terminal is proven by a stage the probe " +
                "opens, so a renamed or deleted fixture must fail here rather " +
                "than inside a native job that only runs on a release");

        // Non-vacuity for the trigger below: the path filter is only worth
        // anything while the probe still reads this exact fixture. A rename on
        // the C++ side would otherwise leave a filter naming a file nothing
        // consumes, and the MDL-only evidence would stop being rebuilt without
        // a single failing check.
        string probe = await File.ReadAllTextAsync(
            Path.Combine(root, "native", "hdSilk", "tests", "hdsilk_probe.cpp"));
        await Assert.That(probe)
            .Contains(
                "SiblingProbeStagePath(probeStagePath, \"omniverse/mdl-only-omnipbr.usda\")",
                StringComparison.Ordinal)
            .Because("VerifyMdlOnlyStageProbe must still open the fixture the filter names");
        await Assert.That(probe)
            .Contains("if (!VerifyMdlOnlyStageProbe(argv[1], argv[2], &error))", StringComparison.Ordinal)
            .Because(
                "a probe helper nothing dispatches proves nothing, so the " +
                "fixture must stay wired into the probe's entry point");

        string native = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "native.yml"));
        string triggers = ReadTriggerBlock(native);
        await Assert.That(triggers).IsNotEmpty();

        const string filter = "'test-assets/omniverse/mdl-only-omnipbr.usda'";
        int occurrences = triggers.Split(filter, StringSplitOptions.None).Length - 1;
        await Assert.That(occurrences)
            .IsEqualTo(2)
            .Because(
                "the fixture drives the MDL-only stage probe that only this " +
                "workflow runs, so editing it must fire the pipeline from a " +
                "pull request as well as from a push; naming it in one block " +
                "only lets a change merge with no MDL evidence at all");

        // The filter is only honest while the workflow still runs the probes
        // that read the fixture. Both halves are CTest runs of hdsilk_probe:
        // the adapter-present one from the MDL build tree, the adapter-absent
        // one from the default build tree this job already tests.
        // MdlNativeProbeRunsFailClosedInBothAdapterStates owns the fail-closed
        // half of that claim.
        await Assert.That(native)
            .Contains("./eng/build-mdl-shim.ps1", StringComparison.Ordinal)
            .Because("the adapter-present half of the MDL-only probe runs from this workflow");
        await Assert.That(native)
            .Contains("-RunProbe", StringComparison.Ordinal)
            .Because("the MDL shim build must still execute the probe rather than only compile it");

        string adapterAbsent = ReadRunCommand(
            ReadStep(ReadJob(native, "build"), "Run Windows native CTest"));
        const string buildRootAssignment = "$buildRoot = 'native\\build\\shim\\win-x64'";
        const string defaultCTestRun = "./eng/run-windows-native-tests.ps1 -BuildRoot $buildRoot";
        await Assert.That(adapterAbsent)
            .Contains(buildRootAssignment, StringComparison.Ordinal)
            .Because("the default native build tree is the adapter-absent configuration");
        await Assert.That(Regex.Count(adapterAbsent, @"(?m)^\s*\$buildRoot\s*="))
            .IsEqualTo(1)
            .Because("discovery and the unfiltered CTest run must use the same build root");
        await Assert.That(adapterAbsent)
            .Contains(defaultCTestRun, StringComparison.Ordinal)
            .Because(
                "the adapter-absent half is the default build tree's own CTest run: " +
                "eng/run-silk-probe.ps1 publishes and runs the managed Silk probe and " +
                "invokes no CTest at all, so it never executes hdsilk_probe and cannot " +
                "be cited as this evidence");
        await Assert.That(adapterAbsent.IndexOf(buildRootAssignment, StringComparison.Ordinal))
            .IsLessThan(adapterAbsent.IndexOf(defaultCTestRun, StringComparison.Ordinal))
            .Because("the default build root must be assigned before the CTest runner uses it");
        await Assert.That(adapterAbsent).DoesNotContain("-TestFilter", StringComparison.Ordinal);
        string runner = await File.ReadAllTextAsync(Path.Combine(root, "eng", "run-windows-native-tests.ps1"));
        await Assert.That(runner).Contains("'--test-dir', $build", StringComparison.Ordinal);
        await Assert.That(runner).Contains("& $ctest @arguments", StringComparison.Ordinal);
        await Assert.That(runner)
            .Contains("--no-tests=error", StringComparison.Ordinal)
            .Because(
                "a run that reports success on an empty test set is not evidence that " +
                "the adapter-absent cases executed");
    }

    /// <summary>
    /// The MDL slice's native evidence is one CTest selected by name out of two
    /// separately configured build trees, and CTest reports success when a name
    /// filter selects nothing.
    /// </summary>
    /// <remarks>
    /// So three independent things have to hold, and none of them implies
    /// another: <c>hdsilk_probe</c> is registered, and registered outside the
    /// <c>OPENUSD_WITH_MDL</c> guard so the adapter-absent build has it too; the
    /// filter <c>eng/build-mdl-shim.ps1</c> hands to <c>-R</c> actually selects
    /// that name; and every run of it fails rather than passes when the
    /// selection is empty. Without the third, a renamed probe would turn the
    /// only MDL gate in the repository into a green step that ran nothing.
    /// </remarks>
    [Test]
    public async Task MdlNativeProbeRunsFailClosedInBothAdapterStates()
    {
        string root = FindRepositoryRoot();
        string cmake = (await File.ReadAllTextAsync(
            Path.Combine(root, "native", "hdSilk", "tests", "CMakeLists.txt")))
            .ReplaceLineEndings("\n");
        string mdlCmake = (await File.ReadAllTextAsync(
            Path.Combine(root, "native", "openusd_mdl", "tests", "CMakeLists.txt")))
            .ReplaceLineEndings("\n");
        string shim = (await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "build-mdl-shim.ps1")))
            .ReplaceLineEndings("\n");
        string silkProbe = (await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "run-silk-probe.ps1")))
            .ReplaceLineEndings("\n");
        string native = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "native.yml"));
        string ci = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "ci.yml"));

        const string registration = "add_test(NAME hdsilk_probe\n";
        int registered = cmake.IndexOf(registration, StringComparison.Ordinal);
        await Assert.That(registered)
            .IsGreaterThan(0)
            .Because(
                "every MDL probe run selects this CTest by name, so an unregistered " +
                "or renamed probe must fail here rather than reach CI as a filter " +
                "that matches nothing");

        int guard = cmake.IndexOf("if(OPENUSD_WITH_MDL)", StringComparison.Ordinal);
        await Assert.That(guard)
            .IsGreaterThan(0)
            .Because("the distillation cases are still compiled only with the adapter");
        int guardEnd = cmake.IndexOf("\nendif()", guard, StringComparison.Ordinal);
        await Assert.That(guardEnd)
            .IsGreaterThan(guard)
            .Because("the adapter guard must still close");
        await Assert.That(registered)
            .IsGreaterThan(guardEnd)
            .Because(
                "the adapter-absent state is the one every base package ships in, so " +
                "registration must sit outside the OPENUSD_WITH_MDL guard; a probe " +
                "registered only with the adapter would leave the default build with " +
                "no MDL evidence at all");

        Match filter = MdlProbeFilter.Match(shim);
        await Assert.That(filter.Success)
            .IsTrue()
            .Because(
                "the filter has to be read out of eng/build-mdl-shim.ps1 rather than " +
                "restated here, or this passes against a stale copy of it");

        string withoutSdk = filter.Groups["withoutSdk"].Value;
        string withSdk = filter.Groups["withSdk"].Value;
        foreach (string expression in new[] { withoutSdk, withSdk })
        {
            await Assert.That(Regex.IsMatch("hdsilk_probe", expression))
                .IsTrue()
                .Because(
                    $"'{expression}' is handed to ctest -R, and a filter that does not " +
                    "select hdsilk_probe runs neither the distillation cases nor the " +
                    "MDL-only stage probe");
        }

        // Non-vacuity for the SDK arm: it claims to add the adapter probes, so
        // those names must exist and the wider filter must actually reach them.
        foreach (string adapterProbe in new[] { "mdl_adapter_probe", "mdl_sdk_adapter_probe" })
        {
            await Assert.That(mdlCmake)
                .Contains($"NAME {adapterProbe}\n", StringComparison.Ordinal)
                .Because("the SDK arm of the filter must name CTests that exist");
            await Assert.That(Regex.IsMatch(adapterProbe, withSdk))
                .IsTrue()
                .Because(
                    $"-MdlSdkRoot widens the filter to cover {adapterProbe}, and a " +
                    "widening that selects nothing new proves nothing new");
        }
        await Assert.That(Regex.IsMatch("mdl_adapter_probe", withoutSdk))
            .IsFalse()
            .Because(
                "the default arm must stay narrow: the adapter probes are not " +
                "configured without an SDK acquisition, so selecting them there would " +
                "either fail the run or, with --no-tests=error, hide which half ran");

        int call = shim.IndexOf("& ctest --test-dir $buildRoot", StringComparison.Ordinal);
        await Assert.That(call)
            .IsGreaterThan(0)
            .Because("the adapter-present half is a filtered CTest run from the MDL build tree");
        int exitCheck = shim.IndexOf("if ($LASTEXITCODE -ne 0)", call, StringComparison.Ordinal);
        await Assert.That(exitCheck)
            .IsGreaterThan(call)
            .Because("a probe whose exit code nothing reads cannot fail the build");

        string invocation = shim[call..exitCheck];
        foreach (string argument in new[]
        {
            "-C Release",
            "-R $probeFilter",
            "--no-tests=error",
            "--output-on-failure",
        })
        {
            await Assert.That(invocation)
                .Contains(argument, StringComparison.Ordinal)
                .Because(
                    $"the filtered MDL probe run must pass {argument}; without " +
                    "--no-tests=error CTest exits 0 when the filter selects nothing, " +
                    "which is the whole failure mode a name filter can have");
        }

        string ciProbe = ReadRunCommand(
            ReadStep(ReadJob(ci, "coverage"), "Execute hdSilk native probe"));
        await Assert.That(ciProbe)
            .IsNotEmpty()
            .Because("ci.yml runs the adapter-absent probe on every push, not only on a release");
        Match ciFilter = Regex.Match(ciProbe, @"-R '(?<expression>[^']+)'");
        await Assert.That(ciFilter.Success)
            .IsTrue()
            .Because("that run selects the probe by name");
        await Assert.That(Regex.IsMatch("hdsilk_probe", ciFilter.Groups["expression"].Value))
            .IsTrue()
            .Because(
                $"'{ciFilter.Groups["expression"].Value}' must still select the CTest " +
                "native/hdSilk/tests/CMakeLists.txt registers");
        await Assert.That(ciProbe)
            .Contains("--no-tests=error", StringComparison.Ordinal)
            .Because(
                "this is the adapter-absent half of the MDL evidence and it is filtered, " +
                "so an empty selection must fail the step rather than pass it");

        string windowsCtest = ReadRunCommand(
            ReadStep(ReadJob(native, "build"), "Run Windows native CTest"));
        await Assert.That(windowsCtest)
            .Contains("./eng/run-windows-native-tests.ps1", StringComparison.Ordinal);
        await Assert.That(windowsCtest).DoesNotContain("-TestFilter", StringComparison.Ordinal);
        string windowsRunner = await File.ReadAllTextAsync(Path.Combine(root, "eng", "run-windows-native-tests.ps1"));
        await Assert.That(windowsRunner)
            .Contains("--no-tests=error", StringComparison.Ordinal)
            .Because(
                "the same adapter-absent probe runs unfiltered from the default win-x64 " +
                "build tree that the adapter-present run is compared against, and a " +
                "build tree that configured no tests must fail rather than report success");

        await Assert.That(silkProbe)
            .DoesNotContain("ctest", StringComparison.Ordinal)
            .Because(
                "eng/run-silk-probe.ps1 publishes and runs the managed OpenUsd.SilkProbe " +
                "executable; it configures, registers and invokes no CTest, so no claim " +
                "may rest on it executing hdsilk_probe");
        await Assert.That(silkProbe)
            .DoesNotContain("hdsilk_probe", StringComparison.Ordinal)
            .Because("the managed Silk probe does not run the native probe under any name");
    }

    [Test]
    public async Task ConsumerCheckoutReportsSurviveATagRelease()
    {
        string root = FindRepositoryRoot();
        string reporter = await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "report-validated-checkout.ps1"));
        foreach (string workflow in new[] { "package.yml", "viewer-distribution.yml" })
        {
            string text = await File.ReadAllTextAsync(
                Path.Combine(root, ".github", "workflows", workflow));

            await Assert.That(text)
                .Contains("./eng/report-validated-checkout.ps1", StringComparison.Ordinal)
                .Because($"{workflow} must use the shared checkout reporter");
        }

        await Assert.That(reporter)
            .DoesNotContain("git rev-parse \"origin/$branch\"", StringComparison.Ordinal)
            .Because(
                "a tag release sets ref_name to the tag, so origin/<ref> does not resolve; " +
                "plain git rev-parse echoes the argument and exits 128, which pwsh " +
                "propagates and fails the step");
        await Assert.That(reporter)
            .Contains(
                "git rev-parse --verify --quiet \"refs/remotes/origin/$branch\"",
                StringComparison.Ordinal)
            .Because("the resolution must fail quietly so the fallback SHA can be used");
        await Assert.That(reporter)
            .Contains("$global:LASTEXITCODE = 0", StringComparison.Ordinal)
            .Because(
                "release run 31250563169 lost all three package jobs because the failed " +
                "rev-parse left a non-zero exit code that the pwsh shell propagated");
    }

    [Test]
    public async Task NarrowOpenUsdInstallCacheYieldsToTheFullNativeCache()
    {
        string root = FindRepositoryRoot();
        string native = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "native.yml"));

        int narrow = native.IndexOf(
            "openusd-install-linux-x64-",
            StringComparison.Ordinal);
        await Assert.That(narrow)
            .IsGreaterThan(0)
            .Because("native.yml must still save the narrow OpenUSD install cache for ci.yml");

        string guard = native[..narrow];
        int step = guard.LastIndexOf("- uses: actions/cache@", StringComparison.Ordinal);
        await Assert.That(step)
            .IsGreaterThan(0)
            .Because("the narrow key must belong to a cache step");

        await Assert.That(guard[step..])
            .Contains("steps.native-cache.outputs.cache-hit != 'true'", StringComparison.Ordinal)
            .Because(
                "both caches write native/install/linux-x64 and the narrow key omits the " +
                "shim headers, so restoring it after a native-cache hit overwrites the " +
                "install metadata sidecar with an older ABI and fails verification, which " +
                "is how release run 31249949333 died");
    }

    [Test]
    public async Task PackageWorkflowRestoresTheCacheTheNativePipelineSaves()
    {
        string root = FindRepositoryRoot();
        string package = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "package.yml"));
        string native = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "native.yml"));

        const string prefix = "native-${{ matrix.rid }}-";
        IReadOnlyList<string> saved = HashFileInputs(native, prefix);
        IReadOnlyList<string> restored = HashFileInputs(package, prefix);

        // Non-vacuity: two empty lists compare equal and would prove nothing.
        await Assert.That(saved.Count)
            .IsGreaterThan(20)
            .Because("native.yml must still key its install cache on hashFiles");
        await Assert.That(restored.Count)
            .IsGreaterThan(20)
            .Because("package.yml must still restore that cache rather than rebuilding");
        await Assert.That(restored)
            .IsEquivalentTo(saved)
            .Because(
                "hashFiles over a different file list yields a different digest, " +
                "so the restore would silently never hit and every packaging push " +
                "would rebuild OpenUSD from source on all three RIDs");

        // The producer saves; the consumer must not, or it can write a smaller
        // archive under the producer's key. actions/cache never overwrites, so
        // native.yml would restore a partial tree from then on.
        await Assert.That(package)
            .Contains("actions/cache/restore@", StringComparison.Ordinal)
            .Because("package.yml consumes the native install and must not save it");
    }

    [Test]
    public async Task PackageWorkflowDefersOnlySelfFiringCacheMisses()
    {
        string root = FindRepositoryRoot();
        string package = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "package.yml"));
        string packageExecution = ReadJob(package, "package-execution");

        await Assert.That(packageExecution)
            .Contains("ready: ${{ steps.native-ready.outputs.ready }}", StringComparison.Ordinal)
            .Because("dependent jobs need a job output that can skip loudly after a deferred native miss");
        await Assert.That(packageExecution)
            .Contains("DEFER_ON_NATIVE_CACHE_MISS:", StringComparison.Ordinal)
            .Because("the cache-miss deferral must be an explicit event-mode decision");
        await Assert.That(packageExecution)
            .Contains("github.event_name == 'push' || github.event_name == 'pull_request'", StringComparison.Ordinal)
            .Because(
                "only self-firing push and pull_request runs may defer; " +
                "release and dispatch runs must not skip gates");
        await Assert.That(packageExecution)
            .Contains("PACKAGE_SMOKE_DEFERRED", StringComparison.Ordinal)
            .Because("a deferred package smoke must leave a searchable notice rather than a silent skip");
        await Assert.That(packageExecution)
            .Contains("workflow_call and workflow_dispatch keep building from source", StringComparison.Ordinal)
            .Because("the release path calls this workflow and must never silently defer package gates");

        string fetchStep = ReadStep(packageExecution, "Fetch locked native sources");
        string buildStep = ReadStep(packageExecution, "Build locked native install");
        await Assert.That(fetchStep)
            .Contains("env.DEFER_ON_NATIVE_CACHE_MISS != 'true'", StringComparison.Ordinal)
            .Because("push and pull_request cache misses must not fetch native sources that will be thrown away");
        await Assert.That(buildStep)
            .Contains("env.DEFER_ON_NATIVE_CACHE_MISS != 'true'", StringComparison.Ordinal)
            .Because("push and pull_request cache misses must not rebuild OpenUSD in the consumer workflow");

        foreach (string step in new[]
        {
            "Download verified native pipeline archive",
            "Extract immutable Windows native archive",
            "Extract immutable Linux native archive",
            "Extract immutable macOS native archive",
            "Verify native install metadata",
            "Build Cesium native install",
            "Build Cesium shim",
            "Execute managed NativeAOT probe",
            "Execute hdSilk NativeAOT probe",
            "Verify Metal package staging",
            "Run required package execution gates",
            "Require Linux ABI-9 SONAME topology and package-only evidence",
            "Require macOS signed Storm child package-only evidence",
        })
        {
            await Assert.That(ReadStep(packageExecution, step))
                .Contains("steps.native-ready.outputs.ready == 'true'", StringComparison.Ordinal)
                .Because($"{step} needs the native install and must skip when the smoke was deferred");
        }
    }

    [Test]
    public async Task ViewerDistributionSmokeOutcomeIsReportedExplicitly()
    {
        string root = FindRepositoryRoot();
        string viewerDistribution = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "viewer-distribution.yml"));

        string smoke = ReadJob(viewerDistribution, "viewer-distribution");
        await Assert.That(smoke)
            .Contains("if: needs.pack-viewer-inputs.outputs.ready == 'true'", StringComparison.Ordinal)
            .Because(
                "missing native artifacts should still defer the expensive smoke instead of " +
                "turning routine native-pipeline lag into a red workflow");

        string passed = ReadJob(viewerDistribution, "viewer-distribution-smoke-passed");
        await Assert.That(passed)
            .Contains("viewer distribution smoke passed", StringComparison.Ordinal)
            .Because("a checks-list reader needs a positive check when the smoke actually ran");
        await Assert.That(passed)
            .Contains("needs.viewer-distribution.result == 'success'", StringComparison.Ordinal)
            .Because("the pass report must be evidence from the smoke job, not only native readiness");

        string deferred = ReadJob(viewerDistribution, "viewer-distribution-smoke-deferred");
        await Assert.That(deferred)
            .Contains("viewer distribution smoke deferred (native artifacts unavailable)", StringComparison.Ordinal)
            .Because("a checks-list reader must not have to infer a deferred smoke from an absent matrix job");
        await Assert.That(deferred)
            .Contains("needs.pack-viewer-inputs.outputs.ready != 'true'", StringComparison.Ordinal)
            .Because("the deferred report must be tied to the same readiness output that gates the smoke");
        await Assert.That(deferred)
            .Contains("This is an expected deferral, not smoke evidence", StringComparison.Ordinal)
            .Because("the run summary must say that the green workflow is not proof of a passed smoke");
    }


    [Test]
    public async Task RenderWorkflowRunsOutsideAReleaseOnEveryHostedLeg()
    {
        string root = FindRepositoryRoot();
        string render = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "render.yml"));
        string native = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "native.yml"));

        string triggers = ReadTriggerBlock(render);
        await Assert.That(triggers).IsNotEmpty();
        await Assert.That(triggers)
            .Contains("workflow_run:", StringComparison.Ordinal)
            .Because("native changes must run render after the verified native archive exists");
        await Assert.That(triggers)
            .Contains("push:", StringComparison.Ordinal)
            .Because(
                "render.yml was release-only until 0.6.0-alpha, which hid stale soak ABI " +
                "constants and capability defects until the release gate");

        foreach (string branch in new[] { "master", "main" })
        {
            await Assert.That(triggers)
                .Contains(branch, StringComparison.Ordinal)
                .Because($"the push trigger must cover '{branch}' or it silently never fires");
        }

        foreach (string path in new[]
        {
            "'.github/workflows/render.yml'",
            "'eng/run-parity-capture.ps1'",
            "'eng/run-platform-smoke.ps1'",
            "'eng/run-native-probe.ps1'",
            "'eng/run-silk-probe.ps1'",
            "'eng/resolve-macos-cgl-capability.ps1'",
            "'tests/OpenUsd.Rendering.ConformanceTests/**'",
            "'src/OpenUsd.Rendering*/**'",
            "'eng/shaders/**'",
        })
        {
            await Assert.That(triggers)
                .Contains(path, StringComparison.Ordinal)
                .Because($"{path} is consumed directly by at least one render leg");
        }

        Match named = Regex.Match(
            triggers,
            @"workflows:\s*\[\s*'(?<title>[^']+)'\s*\]",
            RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(5));
        Match upstream = Regex.Match(
            native,
            @"^name:\s*(?<title>.+?)\s*$",
            RegexOptions.Multiline | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(5));
        await Assert.That(named.Success).IsTrue();
        await Assert.That(upstream.Success).IsTrue();
        await Assert.That(named.Groups["title"].Value)
            .IsEqualTo(upstream.Groups["title"].Value)
            .Because("render.yml triggers on the native pipeline by title, so it must match");

        foreach (string job in new[]
        {
            "windows-wgl",
            "windows-vulkan-required",
            "linux-presentation",
            "macos-arm64",
        })
        {
            await Assert.That(ReadJob(render, job))
                .IsNotEmpty()
                .Because($"the render push gate must keep the hosted {job} leg wired");
        }
    }

    [Test]
    public async Task RenderEvidenceUploadsRequireAnAttemptedConformanceStep()
    {
        string root = FindRepositoryRoot();
        string render = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "render.yml"));
        string windows = ReadJob(render, "windows-wgl");

        foreach ((string executeName, string uploadName, string id) in new[]
        {
            ("Execute native disk output contracts", "Upload native disk output evidence", "windows-disk-output"),
            (
                "Execute native Ptex decoder conformance",
                "Upload native Ptex decoder conformance evidence",
                "windows-ptex-decoder"),
            (
                "Execute native point and mesh preparation conformance",
                "Upload point and mesh preparation conformance evidence",
                "windows-point-mesh"),
        })
        {
            string execute = ReadStep(windows, executeName);
            string upload = ReadStep(windows, uploadName);
            await Assert.That(execute)
                .Contains($"id: {id}", StringComparison.Ordinal);
            Match condition = Regex.Match(
                upload,
                @"(?ms)^        if: >-\n(?<condition>.*?)(?=^        uses:)",
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(5));
            await Assert.That(condition.Success).IsTrue();
            string normalized = Regex.Replace(
                condition.Groups["condition"].Value,
                @"\s+",
                string.Empty,
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(5));
            string expected = "always()&&steps.native-ready.outputs.ready=='true'&&" +
                $"(steps.{id}.outcome=='success'||steps.{id}.outcome=='failure'||" +
                $"steps.{id}.outcome=='cancelled')";
            await Assert.That(normalized).IsEqualTo(expected)
                .Because("skipped execution must not create missing-artifact failures");
            await Assert.That(upload)
                .Contains("if-no-files-found: error", StringComparison.Ordinal)
                .Because("an attempted gate must still report missing evidence");
        }
    }

    [Test]
    public async Task RenderWorkflowReusesNativeArchivesAndNeverRebuildsOnPush()
    {
        string root = FindRepositoryRoot();
        string render = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "render.yml"));
        string native = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "native.yml"));

        const string nativePrefix = "native-${{ matrix.rid }}-";
        IReadOnlyList<string> saved = HashFileInputs(native, nativePrefix);
        await Assert.That(saved.Count)
            .IsGreaterThan(20)
            .Because("native.yml must still key its install cache on hashFiles");

        foreach ((string jobName, string rid) in new[]
        {
            ("windows-wgl", "win-x64"),
            ("windows-vulkan-required", "win-x64"),
            ("linux-presentation", "linux-x64"),
            ("macos-arm64", "osx-arm64"),
        })
        {
            string job = ReadJob(render, jobName);
            await Assert.That(job)
                .Contains("actions/cache/restore@", StringComparison.Ordinal)
                .Because($"{jobName} must restore native.yml's cache rather than saving its own");

            IReadOnlyList<string> restored = HashFileInputs(job, $"native-{rid}-");
            await Assert.That(restored.Count)
                .IsGreaterThan(20)
                .Because($"{jobName} must restore the full native install cache");
            await Assert.That(restored)
                .IsEquivalentTo(saved)
                .Because($"{jobName} must use the exact native.yml cache inputs");

            await Assert.That(job)
                .Contains("DEFER_ON_NATIVE_CACHE_MISS:", StringComparison.Ordinal)
                .Because($"{jobName} needs an explicit push-cache-miss deferral switch");
            await Assert.That(job)
                .Contains("github.event_name == 'push'", StringComparison.Ordinal)
                .Because("only self-firing push runs may defer instead of building OpenUSD");
            await Assert.That(job)
                .Contains("inputs['native-source'] || 'build'", StringComparison.Ordinal)
                .Because("self-firing push runs have no workflow input defaults but still need cache restore");
            await Assert.That(job)
                .Contains("RENDER_SMOKE_DEFERRED", StringComparison.Ordinal)
                .Because("a deferred render smoke must leave a searchable notice");

            string readyStep = ReadStep(job, "Decide native input readiness");
            await Assert.That(readyStep)
                .Contains("$source -eq 'archive'", StringComparison.Ordinal)
                .Because("tag releases pass a native pipeline run id and must be ready in archive mode");
            await Assert.That(readyStep)
                .Contains("steps.native-cache.outputs.cache-hit", StringComparison.Ordinal)
                .Because("push runs may proceed only when the verified native cache is present");
            await Assert.That(readyStep)
                .Contains("DEFER_ON_NATIVE_CACHE_MISS", StringComparison.Ordinal)
                .Because("manual and release runs must not silently skip render gates");

            string prepareStep = ReadStep(job, "Prepare pinned native input");
            await Assert.That(prepareStep)
                .Contains("steps.native-ready.outputs.ready == 'true'", StringComparison.Ordinal)
                .Because($"{jobName} must skip native input staging when the push run deferred");
            await Assert.That(prepareStep)
                .Contains("steps.native-cache.outputs.cache-hit != 'true'", StringComparison.Ordinal)
                .Because($"{jobName} must not call the source-build helper after a cache hit");
        }
    }

    [Test]
    public async Task LinuxStormChildLifecycleSmokeCannotBeSilentlyDropped()
    {
        string root = FindRepositoryRoot();
        string probeCmake = await File.ReadAllTextAsync(Path.Combine(
            root,
            "native",
            "openusd_storm_child",
            "tests",
            "CMakeLists.txt"));
        string probeSource = await File.ReadAllTextAsync(Path.Combine(
            root,
            "native",
            "openusd_storm_child",
            "tests",
            "storm_child_probe_linux.cpp"));
        string runner = await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "run-storm-native-child-linux.sh"));
        string render = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "render.yml"));

        await Assert.That(probeCmake)
            .Contains("NAME openusd_storm_child_lifecycle_smoke\n        COMMAND")
            .Because(
                "the direct-rendering probe skips on hosted Linux Xvfb, so CTest needs a " +
                "separate non-GPU lifecycle smoke that cannot disappear into the old skip");
        await Assert.That(probeCmake)
            .Contains("--lifecycle-smoke", StringComparison.Ordinal)
            .Because("the lifecycle smoke must be a capability-scoped mode of the Linux probe binary");
        await Assert.That(probeCmake)
            .Contains("openusd_storm_child_lifecycle_smoke\n        PROPERTIES TIMEOUT 60")
            .Because("the parent_trap/colormap_trap regression hangs, so the smoke must time out");
        await Assert.That(probeSource)
            .Contains("lifecycle-smoke-context-unavailable", StringComparison.Ordinal)
            .Because("the hosted smoke stops explicitly at the GL context boundary instead of faking GPU proof");
        await Assert.That(probeSource)
            .Contains("The Storm child lifecycle smoke timed out.", StringComparison.Ordinal)
            .Because("a create/destroy hang must fail loudly rather than consuming the whole CI job");
        await Assert.That(runner)
            .Contains("--lifecycle-smoke", StringComparison.Ordinal)
            .Because("archive-mode render jobs run the installed probe directly, not CTest");
        await Assert.That(render)
            .Contains("'eng/run-storm-native-child-linux.sh'", StringComparison.Ordinal)
            .Because("changes to the installed-probe runner must keep triggering the render workflow");
    }

    [Test]
    public async Task RenderWorkflowTagReleaseArchiveModeCannotDeferGates()
    {
        string root = FindRepositoryRoot();
        string render = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "render.yml"));

        foreach (string jobName in new[]
        {
            "windows-wgl",
            "windows-vulkan-required",
            "linux-presentation",
            "macos-arm64",
        })
        {
            string job = ReadJob(render, jobName);
            await Assert.That(job)
                .Contains(
                    "github.event_name == 'workflow_run' && github.event.workflow_run.id",
                    StringComparison.Ordinal)
                .Because($"{jobName} must consume the native pipeline archive after native.yml completes");
            await Assert.That(job)
                .Contains("inputs['native-pipeline-run-id']) && 'archive'", StringComparison.Ordinal)
                .Because(
                    "release.yml invokes render.yml from a tag push; the called workflow still sees " +
                    "event_name == 'push', so readiness must come from the supplied archive input");
            await Assert.That(job)
                .Contains("github.event_name != 'workflow_run' ||", StringComparison.Ordinal)
                .Because("workflow_run should not look for an archive after a failed native pipeline");
        }
    }

    [Test]
    public async Task RenderWorkflowBuildsCesiumShimOnlyForFullPackageGates()
    {
        string root = FindRepositoryRoot();
        string render = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "render.yml"));

        string macos = ReadJob(render, "macos-arm64");
        string linux = ReadJob(render, "linux-presentation");

        await Assert.That(macos)
            .Contains("OPENUSD_PACKAGE_EXECUTION_REQUIRED: 'true'", StringComparison.Ordinal)
            .Because("the macOS render job executes the full package suite under the required-execution gate");
        await Assert.That(macos)
            .Contains("--minimum-expected-tests 26", StringComparison.Ordinal)
            .Because("the macOS render job runs the full package suite, including Cesium package execution");
        await Assert.That(ReadStep(macos, "Build Cesium native install"))
            .Contains("./eng/build-cesium-native.ps1 -Rid osx-arm64 -SkipSmokeProbe", StringComparison.Ordinal)
            .Because(
                "release run 31251906449 failed when the macOS package gate could not find " +
                "libopenusd_cesium.dylib");
        await Assert.That(ReadStep(macos, "Build Cesium shim"))
            .Contains("./eng/build-cesium-shim.ps1 -Rid osx-arm64", StringComparison.Ordinal)
            .Because("the package tests require the runtime shim, not only the Cesium native install");
        // The pinned vcpkg PhysX port has no arm64-osx build, so the macOS job must not pretend to
        // produce physics inputs. A step here would fail the job on a platform that can never have
        // a physics package.
        await Assert.That(ReadStep(macos, "Build PhysX native install"))
            .IsEmpty()
            .Because("the pinned simulation SDK has no macOS build, so no macOS physics input exists");
        await Assert.That(ReadStep(macos, "Build PhysX shim"))
            .IsEmpty()
            .Because("the pinned simulation SDK has no macOS build, so no macOS physics shim exists");
        await Assert.That(macos)
            .Contains("cesium-vcpkg-osx-arm64-${{ hashFiles(", StringComparison.Ordinal)
            .Because("the expensive Cesium vcpkg graph must be cached on the same inputs as package.yml");
        await Assert.That(macos)
            .Contains("eng/build-cesium-shim.ps1", StringComparison.Ordinal)
            .Because("the cache key must change when the shim build changes");

        await Assert.That(linux)
            .Contains("OPENUSD_PACKAGE_EXECUTION_REQUIRED: 'true'", StringComparison.Ordinal)
            .Because("the Linux render job still runs package-test executable gates");
        await Assert.That(linux)
            .DoesNotContain("--minimum-expected-tests", StringComparison.Ordinal)
            .Because("Linux render intentionally runs two filtered non-Cesium package gates, not the full suite");
        await Assert.That(ReadStep(linux, "Build Cesium shim"))
            .IsEmpty()
            .Because("the Linux render job must not spend a half-hour building Cesium for filtered non-Cesium gates");
        await Assert.That(ReadStep(linux, "Build PhysX shim"))
            .IsEmpty()
            .Because("the same applies to the simulation SDK: neither filtered Linux gate needs a solver");
    }

    /// <summary>
    /// Requires the package and release jobs to build physics inputs only where they can exist,
    /// and requires Linux to prove the vehicle path the pinned port does not link for it.
    /// </summary>
    /// <remarks>
    /// Two independent facts about the pinned vcpkg PhysX port are pinned here, because both are
    /// invisible from this repository's sources and both were release blockers.
    ///
    /// The port declares <c>(windows &amp; x64 &amp; !mingw &amp; !uwp) | (linux &amp; x64) |
    /// (linux &amp; arm64)</c>, so an unguarded macOS physics step would fail every package and
    /// release run on that runner.
    ///
    /// The port's CMake config also appends <c>PhysXVehicle2</c> to its aggregate SDK target only
    /// inside an <c>if(WIN32)</c>, while these sources use <c>physx::vehicle2</c> unconditionally.
    /// Windows CI therefore proves nothing about the Linux vehicle path, and a package that
    /// advertises operational vehicles on Linux needs a Linux run to say so.
    /// </remarks>
    [Test]
    public async Task PhysicsWorkflowStepsMatchTheSupportedSimulationPlatforms()
    {
        string root = FindRepositoryRoot();
        string package = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "package.yml"));
        string release = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "release.yml"));

        foreach ((string workflow, string text) in new[]
        {
            ("package.yml", package),
            ("release.yml", release),
        })
        {
            foreach (string step in new[] { "Build PhysX native install", "Build PhysX shim" })
            {
                string body = ReadStep(text, step);
                await Assert.That(body)
                    .IsNotEmpty()
                    .Because($"{workflow} must build the physics inputs it packs");
                await Assert.That(body)
                    .Contains("matrix.rid != 'osx-arm64'", StringComparison.Ordinal)
                    .Because(
                        $"{workflow} step '{step}' must be skipped on macOS; the pinned vcpkg " +
                        "PhysX port declares no arm64-osx support");
            }
        }

        string vehicleProof = ReadStep(package, "Prove Linux PhysX vehicles");
        await Assert.That(vehicleProof)
            .Contains("matrix.rid == 'linux-x64'", StringComparison.Ordinal)
            .Because("the Linux vehicle proof only means something on Linux");
        await Assert.That(vehicleProof)
            .Contains("openusd_physx_vehicle_probe", StringComparison.Ordinal)
            .Because(
                "the pinned port links PhysXVehicle2 only on Windows, so Linux needs its own " +
                "end-to-end vehicle run behind the advertised capability");
    }

    /// <summary>
    /// Requires no workflow to build, pack, or publish a PhysX GPU or device module.
    /// </summary>
    /// <remarks>
    /// The GPU and device modules are packman blobs under NVIDIA proprietary terms, not artifacts
    /// of the BSD-3-Clause PhysX sources, and this project has no redistribution agreement for
    /// them. The packaging refuses them, and this keeps a workflow from reintroducing them by a
    /// different route: an upload path, an extra pack scope, or a resurrected CUDA package id.
    /// </remarks>
    [Test]
    public async Task NoWorkflowPublishesProprietaryPhysXGpuModules()
    {
        string root = FindRepositoryRoot();
        string[] workflows =
        [
            "package.yml",
            "release.yml",
            "render.yml",
            "native.yml",
        ];

        foreach (string workflow in workflows)
        {
            string text = await File.ReadAllTextAsync(
                Path.Combine(root, ".github", "workflows", workflow));
            await Assert.That(text)
                .DoesNotContain("PhysXGpu", StringComparison.Ordinal)
                .Because($"{workflow} must not handle the proprietary PhysX GPU module");
            await Assert.That(text)
                .DoesNotContain("PhysXDevice", StringComparison.Ordinal)
                .Because($"{workflow} must not handle the proprietary PhysX device module");
            await Assert.That(text)
                .DoesNotContain("OpenUsd.Runtime.Physics.Cuda", StringComparison.Ordinal)
                .Because($"{workflow} must not reference a withdrawn CUDA package id");
        }
    }

    [Test]
    public async Task CesiumNativeBuildConfiguresPositionIndependentCode()
    {
        string root = FindRepositoryRoot();
        string buildCesiumNative = await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "build-cesium-native.ps1"));

        await Assert.That(buildCesiumNative)
            .Contains("-DCMAKE_POSITION_INDEPENDENT_CODE=ON", StringComparison.Ordinal)
            .Because(
                "the Linux package-only NativeAOT gate links cesium-native static " +
                "archives into libopenusd_cesium.so, and non-PIC thread_local " +
                "statics can emit executable-only R_X86_64_TPOFF32 relocations");
    }

    [Test]
    public async Task ConsumerWorkflowsAnnounceValidatedCommitAndStaleWorkflowRunCheckouts()
    {
        string root = FindRepositoryRoot();
        string reporter = await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "report-validated-checkout.ps1"));
        foreach (string workflowName in new[] { "package.yml", "viewer-distribution.yml" })
        {
            string workflow = await File.ReadAllTextAsync(
                Path.Combine(root, ".github", "workflows", workflowName));

            await Assert.That(workflow)
                .Contains("./eng/report-validated-checkout.ps1", StringComparison.Ordinal)
                .Because($"{workflowName} must use the shared checkout reporter");
            await Assert.That(workflow)
                .Contains("github.event.pull_request.head.sha", StringComparison.Ordinal)
                .Because($"{workflowName} must pass the pull request's triggering head to the reporter");
            await Assert.That(workflow)
                .Contains("github.event.pull_request.head.repo.full_name", StringComparison.Ordinal)
                .Because($"{workflowName} must identify fork heads before comparing origin branches");
        }

        await Assert.That(reporter)
            .Contains("WORKFLOW_CHECKOUT_VALIDATION", StringComparison.Ordinal)
            .Because("the reporter must say which commit its gates validate");
        await Assert.That(reporter)
            .Contains("WORKFLOW_CHECKOUT_STALE", StringComparison.Ordinal)
            .Because("the reporter must warn when workflow_run validates a commit behind the branch head");
        await Assert.That(reporter)
            .Contains(
                "this is the native artifact pipeline commit and can lag behind the branch head",
                StringComparison.Ordinal)
            .Because("workflow_run failures must not be mistaken for regressions at current branch head");
        await Assert.That(reporter)
            .Contains("git rev-parse --verify --quiet \"refs/remotes/origin/$branch\"", StringComparison.Ordinal)
            .Because("the reporter must compare the validated checkout with the fetched branch head");
        string ci = await File.ReadAllTextAsync(Path.Combine(root, ".github", "workflows", "ci.yml"));
        await Assert.That(ci)
            .Contains("./eng/test-workflow-checkout-report.ps1", StringComparison.Ordinal)
            .Because("CI must execute the checkout reporter's behavioral controls");
    }

    [Test]
    public async Task ViewerDistributionRunsOutsideAReleaseOnEverySupportedRid()
    {
        string root = FindRepositoryRoot();
        string release = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "release.yml"));
        string viewer = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "viewer-distribution.yml"));
        string native = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "native.yml"));

        string releaseViewerJob = ReadJob(release, "viewer-distribution");
        await Assert.That(releaseViewerJob)
            .Contains("if: startsWith(github.ref, 'refs/tags/v')", StringComparison.Ordinal)
            .Because("the release bundle job must stay tag-gated and keep consuming release pack artifacts");
        await Assert.That(releaseViewerJob)
            .Contains("needs: pack", StringComparison.Ordinal)
            .Because("the release bundle job must continue smoking the exact packages produced by release pack");

        string triggers = ReadTriggerBlock(viewer);
        await Assert.That(triggers).IsNotEmpty();
        await Assert.That(triggers)
            .Contains("workflow_run:", StringComparison.Ordinal)
            .Because("native changes must smoke the Viewer bundle after the native archive is available");
        await Assert.That(triggers)
            .Contains("push:", StringComparison.Ordinal)
            .Because("Viewer bundle script changes must run without a tag");
        await Assert.That(triggers)
            .Contains("pull_request:", StringComparison.Ordinal)
            .Because("Viewer bundle changes must be smoke-tested before merge");

        // A trigger that exists but names a branch nothing pushes to is
        // indistinguishable from no trigger, and nothing else would report it.
        foreach (string branch in new[] { "master", "main" })
        {
            await Assert.That(triggers)
                .Contains(branch, StringComparison.Ordinal)
                .Because(
                    $"the push and pull_request triggers must cover '{branch}', or the " +
                    "workflow silently never runs while still appearing to be wired");
        }

        foreach (string path in new[]
        {
            "'.github/workflows/viewer-distribution.yml'",
            "'eng/publish-viewer-bundle.ps1'",
            "'eng/test-viewer-bundle-smoke.ps1'",
            "'src/OpenUsd.Viewer/**'",
            "'src/OpenUsd.Viewer.App/**'",
        })
        {
            await Assert.That(triggers)
                .Contains(path, StringComparison.Ordinal)
                .Because($"{path} changes the Viewer bundle and must trigger a non-release smoke");
        }

        string viewerSmokeJob = ReadJob(viewer, "viewer-distribution");
        foreach (string rid in new[] { "win-x64", "linux-x64", "osx-arm64" })
        {
            await Assert.That(viewerSmokeJob)
                .Contains($"rid: {rid}", StringComparison.Ordinal)
                .Because("the Viewer distribution smoke must run on every RID shipped in a release");
        }

        await Assert.That(viewerSmokeJob)
            .Contains("Download packed Viewer inputs", StringComparison.Ordinal)
            .Because("the non-release smoke must build from freshly packed local inputs, not nuget.org");
        await Assert.That(viewerSmokeJob)
            .Contains("Smoke the installed Viewer bundle", StringComparison.Ordinal)
            .Because("building the archive without executing it would not catch loader and renderer failures");
        await Assert.That(viewerSmokeJob)
            .Contains("Smoke the installed Linux Viewer bundle", StringComparison.Ordinal)
            .Because("the Linux smoke needs the Xvfb leg that catches GL loader regressions");

        const string prefix = "native-${{ matrix.rid }}-";
        IReadOnlyList<string> saved = HashFileInputs(native, prefix);
        IReadOnlyList<string> restored = HashFileInputs(viewer, prefix);

        await Assert.That(restored.Count)
            .IsGreaterThan(20)
            .Because("the push smoke must restore native.yml's install cache rather than rebuilding");
        await Assert.That(restored)
            .IsEquivalentTo(saved)
            .Because("a different hashFiles list silently changes the native cache key");
        await Assert.That(viewer)
            .Contains("actions/cache/restore@", StringComparison.Ordinal)
            .Because("viewer-distribution.yml consumes the native install and must not save it");
    }

    [Test]
    public async Task ViewerDistributionDoesNotCancelSmokeEvidenceAcrossMainPushes()
    {
        string root = FindRepositoryRoot();
        string viewer = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "viewer-distribution.yml"));

        string workflowHeader = viewer[..viewer.IndexOf("jobs:", StringComparison.Ordinal)];
        await Assert.That(workflowHeader)
            .DoesNotContain("cancel-in-progress: true", StringComparison.Ordinal)
            .Because(
                "runs 31251898756, 31249941766, 31248387006, 31245824359, " +
                "31215759239, and 31210681699 showed workflow-level cancellation " +
                "systematically kills the slow osx-arm64 smoke before it reports evidence");

        string packJob = ReadJob(viewer, "pack-viewer-inputs");
        await Assert.That(packJob)
            .Contains("concurrency:", StringComparison.Ordinal)
            .Because("only the cheap pack job should be superseded by newer pushes");
        await Assert.That(packJob)
            .Contains("viewer-distribution-pack-${{ github.ref }}-${{ matrix.rid }}", StringComparison.Ordinal)
            .Because("pack cancellation should be per RID and should not share a group with smoke jobs");
        await Assert.That(packJob)
            .Contains("cancel-in-progress: true", StringComparison.Ordinal)
            .Because("the cheap pack work may still be cancelled when a newer commit supersedes it");

        string viewerSmokeJob = ReadJob(viewer, "viewer-distribution");
        await Assert.That(viewerSmokeJob)
            .DoesNotContain("cancel-in-progress: true", StringComparison.Ordinal)
            .Because("a started smoke job is the evidence producer and must survive later pushes");
        await Assert.That(viewerSmokeJob)
            .DoesNotContain("viewer-distribution-${{ github.ref }}", StringComparison.Ordinal)
            .Because("a ref-wide smoke concurrency group lets every main push kill the pending macOS leg");
    }

    [Test]
    public async Task ViewerDistributionPushSmokeConsumesLocalPackagesBeforeNuGetOrg()
    {
        string root = FindRepositoryRoot();
        string viewer = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "viewer-distribution.yml"));
        string publisher = await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "publish-viewer-bundle.ps1"));

        string triggers = ReadTriggerBlock(viewer);
        await Assert.That(triggers)
            .Contains("'version.json'", StringComparison.Ordinal)
            .Because("a version bump must start a package-only smoke before that version is on nuget.org");

        string packJob = ReadJob(viewer, "pack-viewer-inputs");
        await Assert.That(packJob)
            .Contains("Pack the runtime packages for this RID", StringComparison.Ordinal)
            .Because("push smoke must produce the current RID packages locally");
        await Assert.That(packJob)
            .Contains("Pack the platform-neutral packages", StringComparison.Ordinal)
            .Because("push smoke must produce OpenUsd.Viewer and managed dependencies locally");
        await Assert.That(packJob)
            .Contains("Upload packed Viewer inputs", StringComparison.Ordinal)
            .Because("the smoke job must consume nupkg artifacts rather than project references");

        string smokeJob = ReadJob(viewer, "viewer-distribution");
        await Assert.That(smokeJob)
            .Contains("Download packed Viewer inputs", StringComparison.Ordinal)
            .Because("the push-triggered smoke must not require the current version to exist on nuget.org");
        await Assert.That(smokeJob)
            .Contains("-PackageSource artifacts/nupkg", StringComparison.Ordinal)
            .Because("the generated consumer app must restore OpenUsd packages from the packed local feed");
        await Assert.That(publisher)
            .Contains("<package pattern=\"OpenUsd.*\" />", StringComparison.Ordinal)
            .Because("OpenUsd packages must be source-mapped to the local nupkg feed when one is supplied");

        // The root package id has no dot, so the "OpenUsd.*" glob does not match it. Mapping only
        // that pattern sent OpenUsd itself to nuget.org, which failed the 0.8.0-alpha release with
        // "NU1102 ... Versions from openusd-local were not considered" — and only during a release,
        // because between a bump and its publication is the one window where nuget.org cannot serve
        // the version.
        await Assert.That(publisher)
            .Contains("<package pattern=\"OpenUsd\" />", StringComparison.Ordinal)
            .Because("the root OpenUsd package id is not matched by the OpenUsd.* glob");
        await Assert.That(publisher)
            .DoesNotContain("<ProjectReference", StringComparison.Ordinal)
            .Because("the Viewer distribution smoke must stay package-only, not become a source build");
    }

    [Test]
    public async Task ViewerBundleSmokeCapturesNativeCrashDiagnostics()
    {
        string root = FindRepositoryRoot();
        string smoke = await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "test-viewer-bundle-smoke.ps1"));

        await Assert.That(smoke)
            .Contains("DOTNET_DbgEnableMiniDump", StringComparison.Ordinal)
            .Because("a Unix SIGSEGV can bypass managed stderr and Avalonia tracing");
        await Assert.That(smoke)
            .Contains("COMPlus_DbgEnableMiniDump", StringComparison.Ordinal)
            .Because("older runtime aliases should produce the same dump artifact");
        await Assert.That(smoke)
            .Contains("Library/Logs/DiagnosticReports", StringComparison.Ordinal)
            .Because("macOS writes native crash reports outside the bundle directory");
        await Assert.That(smoke)
            .Contains("viewer macOS crash reports", StringComparison.Ordinal)
            .Because("the CI log must include the report text, not only upload it");
        await Assert.That(smoke)
            .Contains("Copy-MacOSCrashReports -SinceUtc $processStartUtc", StringComparison.Ordinal);
    }

    [Test]
    public async Task ViewerBundleSmokeCapturesLiveHangDiagnosticsBeforeKilling()
    {
        string root = FindRepositoryRoot();
        string smoke = await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "test-viewer-bundle-smoke.ps1"));

        await Assert.That(smoke)
            .Contains("function Capture-HangDiagnostics", StringComparison.Ordinal)
            .Because("run 31245824359 proved the Linux Viewer smoke can hang without crashing");
        await Assert.That(smoke)
            .Contains("dotnet-stack", StringComparison.Ordinal)
            .Because("a managed stack at timeout distinguishes stage-open deadlocks");
        await Assert.That(smoke)
            .Contains("createdump", StringComparison.Ordinal)
            .Because("live process dumps are needed when a hang produces no crash dump");
        await Assert.That(smoke)
            .Contains("Capture-HangDiagnostics -ViewerProcess $process", StringComparison.Ordinal)
            .Because("the process must be captured while it is still hung, before finally kills it");
        await Assert.That(smoke)
            .Contains("viewer hang stack", StringComparison.Ordinal)
            .Because("the timeout diagnostics must appear in the CI log, not only in artifacts");
    }

    [Test]
    public async Task ViewerBundleSmokeBoundsEveryProcessWaitAndOverallRuntime()
    {
        string root = FindRepositoryRoot();
        string smoke = await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "test-viewer-bundle-smoke.ps1"));

        await Assert.That(Regex.Count(
                smoke,
                @"\.WaitForExit\(\s*\)",
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(5)))
            .IsEqualTo(0)
            .Because("the Viewer smoke must not reintroduce unbounded process waits");
        await Assert.That(smoke)
            .Contains("$overallSmokeTimeoutSeconds = $SmokeSeconds + 180", StringComparison.Ordinal)
            .Because(
                "job 93147442138 sat past twenty minutes in a step with a 120-second render wait; " +
                "the script needs a hard smoke ceiling far below the 120-minute job timeout");
        await Assert.That(smoke)
            .Contains("function Stop-ProcessBounded", StringComparison.Ordinal)
            .Because("Stop-Process must be followed by attributed, bounded exit waits");
        await Assert.That(smoke)
            .Contains("SIGKILL", StringComparison.Ordinal)
            .Because("Unix processes that ignore Stop-Process need an explicit forced-kill escalation");
        await Assert.That(smoke)
            .Contains("Archive extraction wait", StringComparison.Ordinal)
            .Because("bundle extraction is a process wait and must report its own expired bound");
        await Assert.That(smoke)
            .Contains("diagnostic tool '$FilePath'", StringComparison.Ordinal)
            .Because("diagnostic helper waits must stay bounded without anonymous timeout messages");

        int capture = smoke.IndexOf("Capture-HangDiagnostics -ViewerProcess $process", StringComparison.Ordinal);
        int renderedStop = smoke.IndexOf(
            "Stop-ProcessBounded -Process $process -Reason \"viewer rendered status was observed\"",
            StringComparison.Ordinal);
        await Assert.That(capture)
            .IsGreaterThan(0)
            .Because("live hang diagnostics must still be captured before any cleanup kill");
        await Assert.That(renderedStop)
            .IsGreaterThan(capture)
            .Because("the bounded normal shutdown must not move ahead of live hang capture");
    }

    [Test]
    public async Task ViewerBundleSmokeInstallsAndEnablesLinuxManagedHangStackCapture()
    {
        string root = FindRepositoryRoot();
        string viewer = await File.ReadAllTextAsync(
            Path.Combine(root, ".github", "workflows", "viewer-distribution.yml"));
        string smoke = await File.ReadAllTextAsync(
            Path.Combine(root, "eng", "test-viewer-bundle-smoke.ps1"));

        string viewerSmokeJob = ReadJob(viewer, "viewer-distribution");
        string diagnosticStep = ReadStep(viewerSmokeJob, "Install Linux hang diagnostic tools");
        await Assert.That(diagnosticStep)
            .Contains("if: matrix.rid == 'linux-x64'", StringComparison.Ordinal)
            .Because("the Linux hang is the reproducible no-crash failure that needs stack evidence");
        await Assert.That(diagnosticStep)
            .Contains("dotnet tool update --global dotnet-stack", StringComparison.Ordinal)
            .Because("run 31251898756 had no dotnet-stack on PATH, so no managed stack was captured");
        await Assert.That(diagnosticStep)
            .Contains("sudo apt-get install -y gdb", StringComparison.Ordinal)
            .Because("run 93142409201 still had opaque native frames, so gdb must capture them");
        await Assert.That(diagnosticStep)
            .Contains("echo \"$HOME/.dotnet/tools\" >> \"$GITHUB_PATH\"", StringComparison.Ordinal)
            .Because("global .NET tools are invisible to later GitHub Actions steps until this path is exported");
        await Assert.That(diagnosticStep)
            .Contains("sudo sysctl -w kernel.yama.ptrace_scope=0", StringComparison.Ordinal)
            .Because("createdump was denied by Ubuntu ptrace_scope=1 while opening /proc/<pid>/mem");

        await Assert.That(smoke)
            .Contains("Get-Command dotnet-stack -ErrorAction SilentlyContinue", StringComparison.Ordinal)
            .Because("the smoke script must tolerate local runs where the diagnostic tool is absent");
        await Assert.That(smoke)
            .Contains("'report', '-p', [string]$ViewerProcess.Id", StringComparison.Ordinal)
            .Because("dotnet-stack report prints the managed stack directly in the timeout log");
        await Assert.That(smoke)
            .Contains("dotnet-stack was not available on PATH.", StringComparison.Ordinal)
            .Because("absence of the optional diagnostic tool should be reported rather than throwing");
        await Assert.That(smoke)
            .Contains("viewer-native-stack.txt", StringComparison.Ordinal)
            .Because("the full gdb native backtrace must be uploaded with the smoke diagnostics");
        await Assert.That(smoke)
            .Contains("Get-Command gdb -ErrorAction SilentlyContinue", StringComparison.Ordinal)
            .Because("the smoke script must tolerate local and hosted runs where gdb is absent");
        await Assert.That(smoke)
            .Contains("'-ex=info threads'", StringComparison.Ordinal)
            .Because("gdb must list thread owners before printing full backtraces");
        await Assert.That(smoke)
            .Contains("'-ex=thread apply all bt full'", StringComparison.Ordinal)
            .Because("gdb must capture native frames and locals to identify the blocking X/GLX call");
        await Assert.That(smoke)
            .Contains("$debuggerName was not available on PATH.", StringComparison.Ordinal)
            .Because(
                "absence of the optional native debugger should be reported rather than " +
                "throwing, and the name is now gdb on Linux or lldb on macOS");
    }

    /// <summary>
    /// Returns the quoted arguments of the <c>hashFiles</c> call anchored on a
    /// cache key prefix, in declaration order.
    /// </summary>
    private static IReadOnlyList<string> HashFileInputs(string workflow, string prefix)
    {
        Match anchor = Regex.Match(
            workflow,
            Regex.Escape(prefix) + @"\$\{\{\s*hashFiles\((?<args>[^)]*)\)",
            RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(5));

        return anchor.Success
            ? [.. Regex.Matches(
                anchor.Groups["args"].Value,
                @"'(?<file>[^']+)'",
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(5))
                .Select(match => match.Groups["file"].Value)]
            : [];
    }

    /// <summary>Splits a workflow into its jobs, keyed by job id.</summary>
    private static IEnumerable<(string Name, string Body)> ReadJobs(string workflow)
    {
        string[] lines = workflow.Split('\n');
        int jobsAt = Array.FindIndex(
            lines,
            line => line.StartsWith("jobs:", StringComparison.Ordinal));
        if (jobsAt < 0)
        {
            yield break;
        }

        string? current = null;
        List<string> body = [];
        for (int index = jobsAt + 1; index < lines.Length; index++)
        {
            Match header = JobHeader.Match(lines[index].TrimEnd('\r'));
            if (header.Success)
            {
                if (current is not null)
                {
                    yield return (current, string.Join("\n", body));
                }

                current = header.Groups["name"].Value;
                body = [];
                continue;
            }

            body.Add(lines[index]);
        }

        if (current is not null)
        {
            yield return (current, string.Join("\n", body));
        }
    }

    /// <summary>Returns one workflow job body by id, or an empty string when absent.</summary>
    private static string ReadJob(string workflow, string name) =>
        ReadJobs(workflow)
            .Where(job => job.Name == name)
            .Select(job => job.Body)
            .FirstOrDefault() ?? string.Empty;

    /// <summary>Returns one workflow step body by display name, or an empty string when absent.</summary>
    private static string ReadStep(string job, string name)
    {
        string header = $"      - name: {name}";
        string[] lines = job.Split('\n');
        int start = Array.FindIndex(
            lines,
            line => line.TrimEnd('\r') == header);
        if (start < 0)
        {
            return string.Empty;
        }

        List<string> step = [];
        for (int index = start; index < lines.Length; index++)
        {
            string line = lines[index].TrimEnd('\r');
            if (index > start && line.StartsWith("      - ", StringComparison.Ordinal))
            {
                break;
            }

            step.Add(line);
        }

        return string.Join("\n", step);
    }

    /// <summary>Returns a workflow step's run block, from the <c>run:</c> key onward.</summary>
    /// <remarks>
    /// A step's comments explain why a flag is there and therefore quote it, so
    /// asserting against the whole step body would pass on the explanation alone
    /// after the flag itself was deleted.
    /// </remarks>
    private static string ReadRunCommand(string step)
    {
        string[] lines = step.Split('\n');
        int start = Array.FindIndex(
            lines,
            line => line.TrimStart().StartsWith("run:", StringComparison.Ordinal));
        return start < 0 ? string.Empty : string.Join("\n", lines[start..]);
    }

    /// <summary>Returns the <c>on:</c> block, up to the next top-level key.</summary>
    private static string ReadTriggerBlock(string workflow)
    {
        string[] lines = workflow.Split('\n');
        int start = Array.FindIndex(
            lines,
            line => line.StartsWith("on:", StringComparison.Ordinal));
        if (start < 0)
        {
            return string.Empty;
        }

        List<string> block = [];
        for (int index = start + 1; index < lines.Length; index++)
        {
            string line = lines[index].TrimEnd('\r');
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                break;
            }

            block.Add(line);
        }

        return string.Join("\n", block);
    }

    private static async Task RunPythonAsync(string workingDirectory, params string[] arguments)
    {
        ProcessStartInfo startInfo = new("python")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(startInfo) ??
            throw new InvalidOperationException("Could not start python.");
        string output = await process.StandardOutput.ReadToEndAsync();
        string error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"python {string.Join(" ", arguments)} failed with exit code {process.ExitCode}.\n" +
                output + error);
        }
    }

    private static async Task<string[]> RunPowerShellLinesAsync(string workingDirectory, params string[] arguments)
    {
        ProcessStartInfo startInfo = new("pwsh")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(startInfo) ??
            throw new InvalidOperationException("Could not start pwsh.");
        string output = await process.StandardOutput.ReadToEndAsync();
        string error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"pwsh {string.Join(" ", arguments)} failed with exit code {process.ExitCode}.\n" +
                output + error);
        }

        return output.Split(
            ['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static IEnumerable<(string Location, string Value)> EnumerateSbomPortableValues(JsonElement root)
    {
        foreach (JsonElement component in root.GetProperty("components").EnumerateArray())
        {
            if (component.TryGetProperty("bom-ref", out JsonElement bomRef))
            {
                yield return ($"component {component.GetProperty("name").GetString()} bom-ref", bomRef.GetString()!);
            }

            if (component.TryGetProperty("properties", out JsonElement properties))
            {
                foreach (JsonElement property in properties.EnumerateArray())
                {
                    yield return (
                        $"component {component.GetProperty("name").GetString()} property " +
                        property.GetProperty("name").GetString(),
                        property.GetProperty("value").GetString()!);
                }
            }
        }

        if (root.GetProperty("metadata").TryGetProperty("properties", out JsonElement metadataProperties))
        {
            foreach (JsonElement property in metadataProperties.EnumerateArray())
            {
                yield return (
                    $"metadata property {property.GetProperty("name").GetString()}",
                    property.GetProperty("value").GetString()!);
            }
        }
    }

    private static bool HasProperty(JsonElement component, string name, string value)
    {
        if (!component.TryGetProperty("properties", out JsonElement properties))
        {
            return false;
        }

        foreach (JsonElement property in properties.EnumerateArray())
        {
            if (property.GetProperty("name").GetString() == name &&
                property.GetProperty("value").GetString() == value)
            {
                return true;
            }
        }

        return false;
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OpenUsd.slnx")))
            {
                return directory.FullName;
            }
            directory = directory.Parent;
        }
        throw new InvalidOperationException("The repository root was not found.");
    }
}
