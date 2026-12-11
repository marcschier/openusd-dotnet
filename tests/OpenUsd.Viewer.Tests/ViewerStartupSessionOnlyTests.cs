// Copyright (c) marcschier. Licensed under the MIT License.

namespace OpenUsd.Viewer.Tests;

[NotInParallel]
public sealed class ViewerStartupSessionOnlyTests
{
    [Test]
    public async Task SessionOnlySourceOpeningRequiresExplicitAutomationOptIn()
    {
        const string name = "OPENUSD_VIEWER_ACCEPT_SESSION_ONLY_SOURCE_OPENING";
        string? previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, null);
            ViewerStartupOptions.Initialize([]);
            await Assert.That(ViewerStartupOptions.AcceptSessionOnlySourceOpening).IsFalse();

            Environment.SetEnvironmentVariable(name, "1");
            ViewerStartupOptions.Initialize([]);
            await Assert.That(ViewerStartupOptions.AcceptSessionOnlySourceOpening).IsTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
            ViewerStartupOptions.Initialize([]);
        }
    }
}
