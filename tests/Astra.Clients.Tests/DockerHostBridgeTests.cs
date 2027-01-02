using Astra.Clients.Config;
using Astra.Clients.Library;
using Astra.Core;
using Astra.Core.Clients;
using Astra.Core.Library;

namespace Astra.Clients.Tests;

/// <summary>Docker host bridging in <see cref="ClientEnvironment"/>, <see cref="SkillLibrary"/> and <see cref="SkillRouter"/> (issue #72).</summary>
public class DockerHostBridgeTests
{
    [Fact]
    public void FromEnvironment_Honors_HostHome_HostOs_And_Enables_Skill_Copy_Mode_In_Container()
    {
        var mounted = Path.Combine(Path.GetTempPath(), "astra-host-home-test");
        var env = ClientEnvironment.FromEnvironment(
            key => key switch
            {
                "ASTRA_HOST_HOME" => mounted,
                "ASTRA_HOST_OS" => "macos",
                "DOTNET_RUNNING_IN_CONTAINER" => "true",
                _ => null,
            },
            defaultHome: "/home/app",
            defaultOs: "linux");

        Assert.Equal(mounted, env.HomeDirectory);
        Assert.Equal("osx", env.Os);
        Assert.True(env.CopySkillPlacements);

        // Container without ASTRA_HOST_HOME still switches Skill placements to copy mode.
        var containerOnly = ClientEnvironment.FromEnvironment(
            key => key == "DOTNET_RUNNING_IN_CONTAINER" ? "true" : null,
            defaultHome: "/home/app",
            defaultOs: "linux");
        Assert.Equal("/home/app", containerOnly.HomeDirectory);
        Assert.Equal("linux", containerOnly.Os);
        Assert.True(containerOnly.CopySkillPlacements);

        // Plain host run keeps symlinks and native OS.
        var native = ClientEnvironment.FromEnvironment(_ => null, defaultHome: "/Users/me", defaultOs: "osx");
        Assert.Equal("/Users/me", native.HomeDirectory);
        Assert.Equal("osx", native.Os);
        Assert.False(native.CopySkillPlacements);
    }

    [Fact]
    public async Task CopySkillPlacements_Writes_Real_Managed_Copies_Instead_Of_Container_Symlinks()
    {
        var root = Path.Combine(Path.GetTempPath(), "astra-docker-skills-" + Guid.NewGuid().ToString("N"));
        var home = Path.Combine(root, "host-home");
        var data = Path.Combine(root, "data");
        var srcSkill = Path.Combine(root, "src-skill");
        try
        {
            Directory.CreateDirectory(Path.Combine(home, ".claude"));
            Directory.CreateDirectory(srcSkill);
            File.WriteAllText(Path.Combine(srcSkill, "SKILL.md"), "---\nname: demo\ndescription: Docker host skill\n---\nHello");

            var env = new ClientEnvironment(home, "linux", copySkillPlacements: true);
            var paths = new AstraPaths(data);
            var ledger = new MemoryLedger();
            var library = new SkillLibrary(env, paths, ledger);

            var candidate = new SkillCandidate("demo", "Docker host skill", srcSkill, "new", null);
            await library.InstallAsync([candidate], SkillSourceKinds.Local, null, [ClientKinds.ClaudeCode]);

            var placed = Path.Combine(home, ".claude", "skills", "demo");
            Assert.True(Directory.Exists(placed));
            Assert.False(FsLinks.IsLink(placed));
            Assert.True(File.Exists(Path.Combine(placed, FsLinks.ManagedMarker)));
            Assert.Contains("Hello", File.ReadAllText(Path.Combine(placed, "SKILL.md")));

            // Skill router also writes a self-contained copy with relative .skills/ paths for the host.
            var resources = new MemoryResourceLedger();
            var router = new SkillRouter(env, paths, ledger, resources);
            await library.SetAsync("demo", ClientKinds.ClaudeCode, on: false, confirm: false);
            await router.EnableAsync(ClientKinds.ClaudeCode);

            var routerEntry = Path.Combine(home, ".claude", "skills", SkillRouter.EntryName);
            Assert.True(Directory.Exists(routerEntry));
            Assert.False(FsLinks.IsLink(routerEntry));
            Assert.Contains(".skills/demo/SKILL.md", File.ReadAllText(Path.Combine(routerEntry, "SKILL.md")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class MemoryLedger : ILibraryLedger
    {
        private readonly Dictionary<string, LibrarySkillRecord> _skills = new(StringComparer.Ordinal);
        private readonly Dictionary<string, LibraryPlacementRecord> _placements = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<LibrarySkillRecord>> ListSkillsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<LibrarySkillRecord>>(_skills.Values.ToList());
        public Task<LibrarySkillRecord?> GetSkillAsync(string name, CancellationToken ct = default) =>
            Task.FromResult(_skills.GetValueOrDefault(name));
        public Task UpsertSkillAsync(LibrarySkillRecord skill, CancellationToken ct = default)
        {
            _skills[skill.Name] = skill;
            return Task.CompletedTask;
        }
        public Task DeleteSkillAsync(string name, CancellationToken ct = default)
        {
            _skills.Remove(name);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<LibraryPlacementRecord>> ListPlacementsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<LibraryPlacementRecord>>(_placements.Values.ToList());
        public Task<IReadOnlyList<LibraryPlacementRecord>> ListPlacementsAsync(string skillName, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<LibraryPlacementRecord>>(
                _placements.Values.Where(p => p.SkillName == skillName).ToList());
        public Task UpsertPlacementAsync(LibraryPlacementRecord placement, CancellationToken ct = default)
        {
            _placements[placement.Path] = placement;
            return Task.CompletedTask;
        }
        public Task DeletePlacementAsync(string path, CancellationToken ct = default)
        {
            _placements.Remove(path);
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryResourceLedger : ILibraryResourceLedger
    {
        private readonly List<LibraryWriteRecord> _writes = [];
        private readonly HashSet<string> _routers = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<LibraryItemRecord>> ListItemsAsync(string? kind = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<LibraryItemRecord>>([]);
        public Task<LibraryItemRecord?> GetItemAsync(string id, CancellationToken ct = default) => Task.FromResult<LibraryItemRecord?>(null);
        public Task<LibraryItemRecord?> GetItemByNameAsync(string kind, string name, CancellationToken ct = default) => Task.FromResult<LibraryItemRecord?>(null);
        public Task UpsertItemAsync(LibraryItemRecord item, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteItemAsync(string id, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<LibraryWriteRecord>> ListWritesAsync(string? itemId = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<LibraryWriteRecord>>(_writes.Where(w => itemId is null || w.ItemId == itemId).ToList());
        public Task UpsertWriteAsync(LibraryWriteRecord write, CancellationToken ct = default)
        {
            _writes.RemoveAll(w => w.Id == write.Id);
            _writes.Add(write);
            return Task.CompletedTask;
        }
        public Task DeleteWriteAsync(string id, CancellationToken ct = default)
        {
            _writes.RemoveAll(w => w.Id == id);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<LibraryProjectRecord>> ListProjectsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<LibraryProjectRecord>>([]);
        public Task UpsertProjectAsync(LibraryProjectRecord project, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteProjectAsync(string path, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> ListRouterClientsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(_routers.ToList());
        public Task SetRouterClientAsync(string client, bool enabled, CancellationToken ct = default)
        {
            if (enabled) _routers.Add(client); else _routers.Remove(client);
            return Task.CompletedTask;
        }
    }
}
