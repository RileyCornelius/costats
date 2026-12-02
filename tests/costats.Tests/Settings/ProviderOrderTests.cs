using costats.Application.Settings;
using Xunit;

namespace costats.Tests.Settings;

public sealed class ProviderOrderTests
{
    private static readonly string[] Defaults = ["claude", "codex", "copilot", "cursor", "antigravity"];

    [Fact]
    public void Apply_NoSavedOrder_KeepsDefaults()
    {
        Assert.Equal(Defaults, ProviderOrder.Apply(Defaults, null));
    }

    [Fact]
    public void Apply_FullSavedOrder_UsesIt()
    {
        string[] saved = ["cursor", "claude", "antigravity", "codex", "copilot"];

        Assert.Equal(saved, ProviderOrder.Apply(Defaults, saved));
    }

    [Fact]
    public void Apply_PartialStaleAndDuplicateIds_AppendsMissingInDefaultOrder()
    {
        string[] saved = ["Copilot", "removed", "copilot", "claude"];

        Assert.Equal(["copilot", "claude", "codex", "cursor", "antigravity"], ProviderOrder.Apply(Defaults, saved));
    }
}
