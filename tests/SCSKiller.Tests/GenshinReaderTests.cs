using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SCSKiller.Core;
using SCSKiller.Core.Carved;
using SCSKiller.Core.Planning;
using SCSKiller.Core.Unity;
using Xunit;

namespace SCSKiller.Tests;

public sealed class GenshinReaderTests
{
    [Fact]
    public void Detects_verified_layout_without_UnityPlayer()
    {
        using var f = new Install();
        var engine = new UnityReader().Detect(f.Game);
        Assert.NotNull(engine);
        Assert.Equal("Unity", engine.Family);
        Assert.Equal("Genshin-BLB3", engine.Fork);
        Assert.Null(engine.Unsupported);
        Assert.Equal("D3D11", engine.GraphicsApi);
        Assert.True(engine.ApiGuessed);
    }

    [Fact]
    public void Does_not_admit_an_unrelated_executable_without_UnityPlayer()
    {
        using var f = new Install();
        Assert.Null(new UnityReader().Detect(f.Game with { ExePath = Path.Combine(f.Root, "Other.exe") }));
    }

    [Fact]
    public void Indexes_raw_objects_and_keeps_SM5_and_SM6_in_separate_maps()
    {
        using var f = new Install();
        var index = new UnityReader().Index(f.Game, f.Engine, null, default);
        Assert.Equal(2, index.Shaders.Count);
        Assert.Equal(2, index.Maps.Count);
        Assert.All(index.Maps, map => Assert.All(map.Shaders, sha =>
            Assert.Equal(index.Shaders[sha].ShaderModel.Contains("_6_") ? "PCD3D_SM6" : "PCD3D_SM5", map.Platform)));
    }

    [Fact]
    public void Dx11_plan_prepares_install_and_recorded_shaders_once()
    {
        using var f = new Install();
        var reader = new UnityReader();
        var index = reader.Index(f.Game, f.Engine, null, default);
        var installed = Shader(false);
        var recorded = Dxbc.Container("SHDR"u8, [0x50, 0, 5, 0, 2, 0, 0, 0]);
        var sm6 = Shader(true);
        var installedHash = PsoDb.Hex(SHA1.HashData(installed));
        var recordedHash = PsoDb.Hex(SHA1.HashData(recorded));
        var sm6Hash = PsoDb.Hex(SHA1.HashData(sm6));
        var db = Path.Combine(f.Root, "recording.db");
        using (var stream = File.Create(db))
        {
            PsoDb.WriteBlob(stream, installedHash, installed);
            PsoDb.WriteBlob(stream, recordedHash, recorded);
            PsoDb.WriteBlob(stream, sm6Hash, sm6);
        }

        var planner = new Planner();
        var recording = new Recording(db);
        var caps = new VendorCaps("nvidia-1", true, true, false);
        var plan = planner.Build(f.Game, f.Engine, index, recording, caps, Path.Combine(f.Root, "plan"), null, default);
        Assert.Equal(2, plan.Stats.D3D11Shaders);

        var work = Path.Combine(f.Root, "work");
        planner.Materialize(plan, f.Game, f.Engine, reader, recording, work, default);
        var generated = PsoDb.Read(Path.Combine(work, "scskiller_gen.db")).Where(r => r.Tag == '1').ToArray();
        Assert.Equal(2, generated.Length);
        Assert.Equal(new[] { installedHash, recordedHash }.Order(), Rehydrate.References(generated).Order());
        Assert.Equal("0 0", File.ReadAllText(Path.Combine(work, Planner.SkippedFile)));
    }

    [Fact]
    public void Materializes_each_requested_hash_once_and_rejects_changed_bytes()
    {
        using var f = new Install();
        var reader = new UnityReader();
        var index = reader.Index(f.Game, f.Engine, null, default);
        Assert.Equal(2, index.Shaders.Count);
        var got = new Dictionary<string, byte[]>();
        reader.ReadShaders(f.Game, f.Engine, index.Shaders.Keys.ToHashSet(), (sha, code) => got.Add(sha, code), default);
        Assert.Equal(2, got.Count);
        Assert.All(got, item => Assert.Equal(item.Key, Convert.ToHexStringLower(SHA1.HashData(item.Value))));
        File.WriteAllBytes(f.Assets, Serialized((48, new byte[256])));
        got.Clear();
        reader.ReadShaders(f.Game, f.Engine, index.Shaders.Keys.ToHashSet(), (sha, code) => got.Add(sha, code), default);
        Assert.Empty(got);
    }

    [Fact]
    public void Rejects_bad_container_checksums()
    {
        using var f = new Install();
        var bad = Shader(false); bad[4] ^= 1;
        File.WriteAllBytes(f.Assets, Serialized((48, bad)));
        Assert.Empty(new UnityReader().Index(f.Game, f.Engine, null, default).Shaders);
    }

    [Fact]
    public void Cancelled_scan_does_not_start_reading()
    {
        using var f = new Install();
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => new UnityReader().Index(f.Game, f.Engine, null, cts.Token));
    }

    [Fact]
    public void Missing_source_does_not_emit_stale_shader_bytes()
    {
        using var f = new Install(); var reader = new UnityReader();
        var index = reader.Index(f.Game, f.Engine, null, default);
        File.Delete(f.Assets);
        reader.ReadShaders(f.Game, f.Engine, index.Shaders.Keys.ToHashSet(), (_, _) => Assert.Fail("Stale source emitted"), default);
    }

    [Fact]
    public void Cancellation_at_final_progress_is_observed()
    {
        using var f = new Install(); using var cts = new CancellationTokenSource();
        var progress = new InlineProgress<(int Done, int Total)>(p => { if (p.Done == p.Total) cts.Cancel(); });
        Assert.Throws<OperationCanceledException>(() => new UnityReader().Index(f.Game, f.Engine, null, progress, cts.Token));
    }

    internal sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    [Fact]
    public void Counts_files_without_a_progress_callback()
    {
        using var f = new Install(); var lines = new List<string>();
        new UnityReader().Index(f.Game, f.Engine, new InlineProgress<string>(lines.Add), default);
        Assert.Contains("2 files", lines.Last());
    }

    [Fact]
    public void Skips_unsupported_non_BLB3_block_file_and_logs_it()
    {
        using var f = new Install();
        string badBlock = Path.Combine(f.Data, "StreamingAssets", "AssetBundles", "blocks", "unknown.blk");
        File.WriteAllBytes(badBlock, new byte[64]);
        var lines = new List<string>();
        var index = new UnityReader().Index(f.Game, f.Engine, new InlineProgress<string>(lines.Add), default);
        Assert.Equal(2, index.Shaders.Count);
        Assert.Contains(lines, l => l.Contains("resource skipped") && l.Contains("unknown.blk"));
        Assert.Contains("1 skipped resources", lines.Last());
    }

    [Fact]
    public void Stamp_matches_with_trailing_separator_on_data_path()
    {
        using var f = new Install();
        Assert.Equal(GenshinReader.Stamp(f.Data), GenshinReader.Stamp(f.Data + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void Detects_last_run_api_from_output_log_when_Player_log_is_absent()
    {
        using var f = new Install();
        string localLow = Path.Combine(f.Root, "LocalLow");
        string logDir = Path.Combine(localLow, "miHoYo", "GenshinTest");
        Directory.CreateDirectory(logDir);
        File.WriteAllLines(Path.Combine(f.Data, "app.info"), ["miHoYo", "GenshinTest"]);
        File.WriteAllText(Path.Combine(logDir, "output_log.txt"), "Direct3D:\n    Version:  Direct3D 11.0 [level 11.1]\n");

        var reader = new UnityReader { LocalLow = localLow };
        var engine = reader.Detect(f.Game);
        Assert.NotNull(engine);
        Assert.Equal("D3D11 (last run)", engine.GraphicsApi);
        Assert.False(engine.ApiGuessed);

        // Player.log takes precedence when both exist (e.g. Unity 2019+ where output_log.txt is CEF webview output).
        File.WriteAllText(Path.Combine(logDir, "Player.log"), "Direct3D:\n    Version:  Direct3D 12.0 [level 12.1]\n");
        var upgraded = reader.Detect(f.Game);
        Assert.NotNull(upgraded);
        Assert.Equal("D3D12 (last run)", upgraded.GraphicsApi);
        Assert.False(upgraded.ApiGuessed);
    }

    [Fact]
    public void Indexes_and_materializes_embedded_player_binary_shaders_and_updates_stamp()
    {
        using var f = new Install();
        var reader = new UnityReader();
        var stampBefore = reader.IndexStamp(f.Game, f.Engine);
        var embedded = Dxbc.Container("SHDR"u8, [0x40, 0, 1, 0, 2, 0, 0, 0]);
        var embeddedSha = Convert.ToHexStringLower(SHA1.HashData(embedded));
        File.WriteAllBytes(f.Game.ExePath, new byte[64].Concat(embedded).Concat(new byte[32]).ToArray());

        var stampAfter = reader.IndexStamp(f.Game, f.Engine);
        Assert.NotEqual(stampBefore, stampAfter);

        var index = reader.Index(f.Game, f.Engine, null, default);
        Assert.True(index.Shaders.TryGetValue(embeddedSha, out var info));
        Assert.Equal((Stage.Vertex, "vs_4_0"), (info.Stage, info.ShaderModel));
        var got = new Dictionary<string, byte[]>();
        reader.ReadShaders(f.Game, f.Engine, new HashSet<string> { embeddedSha }, (sha, bytes) => got.Add(sha, bytes), default);
        Assert.Equal(embedded, Assert.Single(got).Value);
    }

    [Fact]
    public void Parallel_index_is_deterministic_across_multiple_files()
    {
        using var f = new Install();
        var extra1 = Dxbc.Container("SHDR"u8, [0x50, 0, 1, 0, 2, 0, 0, 0]);
        var extra2 = Dxbc.Container("SHDR"u8, [0x50, 0, 2, 0, 2, 0, 0, 0]);
        File.WriteAllBytes(Path.Combine(f.Data, "sharedassets0.assets"), Serialized((48, extra1)));
        File.WriteAllBytes(Path.Combine(f.Data, "sharedassets1.assets"), Serialized((48, extra2)));

        var reader = new UnityReader();
        var a = reader.Index(f.Game, f.Engine, null, default);
        var b = reader.Index(f.Game, f.Engine, null, default);
        Assert.Equal(4, a.Shaders.Count);
        Assert.Equal(a.ContentHash, b.ContentHash);
        Assert.Equal(a.Shaders.Keys.Order(), b.Shaders.Keys.Order());
        Assert.Equal(a.Maps.Select(m => m.Hash), b.Maps.Select(m => m.Hash));
    }

    internal static byte[] Shader(bool dxil)
    {
        byte[] program = new byte[dxil ? 24 : 8];
        BinaryPrimitives.WriteUInt32LittleEndian(program, dxil ? 0x60u : 0x50u);
        BinaryPrimitives.WriteUInt32LittleEndian(program.AsSpan(4), (uint)program.Length / 4);
        return Dxbc.Container(dxil ? "DXIL"u8 : "SHDR"u8, program);
    }

    internal static byte[] Serialized(params (int ClassId, byte[] Bytes)[] objects)
    {
        using var meta = new MemoryStream(); using var w = new BinaryWriter(meta);
        w.Write(Encoding.UTF8.GetBytes("2017.4.30f1\0")); w.Write(19); w.Write((byte)0); w.Write(objects.Length);
        foreach (var obj in objects) { w.Write(obj.ClassId); w.Write((byte)0); w.Write((short)-1); w.Write(new byte[16]); }
        w.Write(objects.Length); uint offset = 0;
        for (int i = 0; i < objects.Length; i++)
        {
            while (meta.Position % 4 != 0) w.Write((byte)0);
            w.Write((long)i + 1); w.Write(offset); w.Write(objects[i].Bytes.Length); w.Write(i); offset += (uint)objects[i].Bytes.Length;
        }
        int dataAt = 20 + (int)meta.Length; byte[] result = new byte[dataAt + offset];
        void Be(int at, int value) => BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(at), value);
        Be(0, (int)meta.Length); Be(4, result.Length); Be(8, 17); Be(12, dataAt);
        meta.ToArray().CopyTo(result, 20);
        foreach (var obj in objects) { obj.Bytes.CopyTo(result, dataAt); dataAt += obj.Bytes.Length; }
        return result;
    }

    internal sealed class Install : IDisposable
    {
        public string Root { get; } = Path.Combine(AppContext.BaseDirectory, "installs", Guid.NewGuid().ToString("N"));
        public string Data => Path.Combine(Root, "YuanShen_Data");
        public string Assets => Path.Combine(Data, "globalgamemanagers.assets");
        public Game Game => new("test:genshin", "Synthetic Genshin fixture", Store.Manual, Root, Path.Combine(Root, "YuanShen.exe"));
        public EngineInfo Engine => new("Unity", "2017.4.30f1", "Genshin-BLB3", "D3D11", false, null);
        public Install()
        {
            Directory.CreateDirectory(Path.Combine(Data, "StreamingAssets", "AssetBundles", "blocks"));
            File.WriteAllBytes(Game.ExePath, []);
            File.WriteAllBytes(Path.Combine(Data, "globalgamemanagers"), Serialized((141, new byte[] { 2, 0, 0, 0, 2, 0, 0, 0, 18, 0, 0, 0 })));
            File.WriteAllBytes(Assets, Serialized((48, new byte[13].Concat(Shader(false)).Concat(Shader(true)).ToArray())));
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
