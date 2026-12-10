using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using OdradekSharp.Ds2;
using OdradekSharp.Exe;
using OdradekSharp.Export;
using OdradekSharp.Rtti;

namespace OdradekSharp;

public static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("ERROR: " + e.Message);
            if (Environment.GetEnvironmentVariable("ODRADEKSHARP_TRACE") == "1")
                Console.Error.WriteLine(e);
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("""
                odradeksharp - Decima / Death Stranding 2 asset reader (C# port of odradek)

                usage:
                  odradeksharp info    <gameDir>                    game + graph summary
                  odradeksharp groups  <gameDir> [--limit N]        list streaming-graph groups
                  odradeksharp types   <gameDir> [--filter S]       type names present in the graph
                  odradeksharp find    <gameDir> <TypeName> [--limit N] [--all]
                  odradeksharp read        <gameDir> <group>:<index>    dump one object
                  odradeksharp dump        <gameDir> <TypeName> --out <dir> [--limit N]
                  odradeksharp refs        <gameDir> <group>:<index> [--parents] [--groups g1,g2]
                  odradeksharp anims       <gameDir> <group>:<index> [--json] [--out F]
                  odradeksharp exe-rtti    <gameDir> <pattern> [--limit N]
                  odradeksharp exe-states  <gameDir> <statePrefix> [--vslot 0x68] [--cur-offset 0x9c] [--anim-comp G:I] [--json] [--out F]
                  odradeksharp odradek-map   <gameDir> [--out F.json] [--md F.md]
                  odradeksharp export-bundle <gameDir> --out <dir> [--vgmstream <vgmstream-cli.exe>]
                  odradeksharp rtti          [--types <types.json>]     load types.json and print statistics

                --all       include derived types when matching (default: true)
                --subgroups read child groups while reading a group (default: true)
                --verbose   print one line per game data file that is not mounted
                """);
            return 0;
        }

        var cmd = args[0];
        var rest = args.Skip(1).ToArray();
        switch (cmd)
        {
            case "rtti": return Rtti(rest);
            case "info": return Info(rest);
            case "groups": return Groups(rest);
            case "types": return Types(rest);
            case "find": return Find(rest);
            case "group": return GroupInfo(rest);
            case "hex": return Hex(rest);
            case "trace": return TraceGroup(rest);
            case "read": return Read(rest);
            case "dump": return Dump(rest);
            case "refs": return Refs(rest);
            case "anims": return Anims(rest);
            case "exe-rtti": return ExeRtti(rest);
            case "exe-states": return ExeStates(rest);
            case "odradek-map": return OdradekMap(rest);
            case "export-bundle": return ExportBundle(rest);
            default:
                Console.Error.WriteLine($"unknown command: {cmd}");
                return 2;
        }
    }

    private static string? Opt(string[] a, string name)
    {
        for (var i = 0; i < a.Length - 1; i++)
            if (a[i] == name) return a[i + 1];
        return null;
    }

    private static bool Flag(string[] a, string name) => a.Contains(name);

    private static int OptInt(string[] a, string name, int fallback)
    {
        var s = Opt(a, name);
        if (s is null) return fallback;
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
            return hex;
        return int.TryParse(s, out var v) ? v : fallback;
    }

    private static int Rtti(string[] a)
    {
        var path = Opt(a, "--types") ?? Path.Combine(AppContext.BaseDirectory, "Data", "types.json");
        using var factory = TypeFactory.Load(path, Path.Combine(Path.GetDirectoryName(path)!, "extensions.json"));
        var errors = new List<string>();
        foreach (var name in factory.KnownNames)
        {
            try { factory.Resolve(name); }
            catch (Exception e) { errors.Add($"{name}: {e.Message}"); }
        }
        Console.WriteLine($"definitions: {factory.KnownNames.Count}  resolved: {factory.Types.Count}  errors: {errors.Count}");
        foreach (var g in factory.Types.Values.GroupBy(t => t.Kind).OrderByDescending(g => g.Count()))
            Console.WriteLine($"  {g.Key,-10} {g.Count()}");
        return errors.Count == 0 ? 0 : 1;
    }

    private static DecimaGame OpenGame(string[] a, out int consumed)
    {
        consumed = 1;
        if (a.Length < 1) throw new ArgumentException("missing <gameDir>");
        return DecimaGame.Open(a[0], Opt(a, "--types"), Opt(a, "--extensions"), Flag(a, "--verbose"));
    }

    private static int Info(string[] a)
    {
        var sw = Stopwatch.StartNew();
        using var game = OpenGame(a, out _);
        Console.WriteLine($"game root      : {game.Root}");
        Console.WriteLine($"graph file     : {game.StreamingGraphPath}");
        Console.WriteLine($"load time      : {sw.ElapsedMilliseconds} ms");
        Console.WriteLine($"types in graph : {game.Graph.TypeTable.Count}");
        Console.WriteLine($"groups         : {game.Graph.Groups.Count}");
        Console.WriteLine($"files          : {game.Graph.Files.Count}");
        Console.WriteLine($"link table     : {game.Graph.LinkTable.Length} bytes");
        var roots = game.Graph.Groups.Sum(g => g.Roots.Count);
        Console.WriteLine($"root objects   : {roots}");
        Console.WriteLine();
        Console.WriteLine("first groups:");
        foreach (var g in game.Graph.Groups.OrderBy(g => g.Id).Take(10))
            Console.WriteLine($"  {g.Id,8}  objects={g.Types.Count,7}  spans={g.Spans.Count,4}  subgroups={g.SubGroups.Count,3}  linkStart={g.LinkStart}");
        return 0;
    }

    private static int Groups(string[] a)
    {
        using var game = OpenGame(a, out _);
        var limit = OptInt(a, "--limit", int.MaxValue);
        var byId = Flag(a, "--by-id");
        var groups = byId ? game.Graph.Groups.OrderBy(g => g.Id) : game.Graph.Groups.AsEnumerable();
        var count = 0;
        foreach (var g in groups)
        {
            if (count++ >= limit) break;
            var typeNames = g.Types.Select(t => t.Name).Distinct().Take(3);
            Console.WriteLine($"{g.Id,8}  objects={g.Types.Count,7}  spans={g.Spans.Count,4}  " +
                              $"locators={g.Locators.Count,6}  subgroups={g.SubGroups.Count,3}  [{string.Join(", ", typeNames)}]");
        }
        Console.WriteLine($"total groups: {game.Graph.Groups.Count}");
        return 0;
    }

    private static int Types(string[] a)
    {
        using var game = OpenGame(a, out _);
        var filter = Opt(a, "--filter");
        var stats = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var group in game.Graph.Groups)
            foreach (var type in group.Types)
                stats[type.Name] = stats.GetValueOrDefault(type.Name) + 1;
        foreach (var (name, count) in stats
                     .Where(kv => filter is null || kv.Key.Contains(filter, StringComparison.OrdinalIgnoreCase))
                     .OrderByDescending(kv => kv.Value))
            Console.WriteLine($"{count,9}  {name}");
        Console.WriteLine($"distinct types: {stats.Count}");
        return 0;
    }

    private static int Find(string[] a)
    {
        if (a.Length < 2) throw new ArgumentException("usage: find <gameDir> <TypeName>");
        using var game = OpenGame(a, out _);
        var typeName = a[1];
        var limit = OptInt(a, "--limit", 20);
        var includeDerived = !Flag(a, "--exact");
        var total = 0;
        foreach (var (id, type) in game.FindObjects(typeName, includeDerived))
        {
            total++;
            if (total <= limit) Console.WriteLine($"{id,-14} {type.Name}");
        }
        Console.WriteLine($"total {typeName}: {total}" + (total > limit ? $" (showing first {limit})" : ""));
        return 0;
    }

    /// <summary>trace &lt;gameDir&gt; &lt;groupId&gt; [index] — per-object byte ranges inside the group's spans.</summary>
    private static int TraceGroup(string[] a)
    {
        using var game = OpenGame(a, out _);
        var id = int.Parse(a[1]);
        // ReadGroup goes through the per-thread reader, so the trace must be enabled on *that* one;
        // setting it on game.Objects (used only by one-shot reads) produced empty output.
        var reader = game.ReaderForCurrentThread;
        reader.TraceEnabled = true;
        try
        {
            reader.ReadGroup(id, !Flag(a, "--no-subgroups"));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("read aborted: " + e.Message);
        }
        foreach (var (index, type, start, end, file, spanLength) in reader.Trace)
            Console.WriteLine($"[{index,5}] {type,-42} {start,10}..{end,-10} size={end - start,-8} span={spanLength} {file}");
        return 0;
    }

    /// <summary>Dump raw bytes of a mounted game file: hex &lt;gameDir&gt; &lt;devicePath&gt; &lt;offset&gt; &lt;length&gt;</summary>
    private static int Hex(string[] a)
    {
        using var game = OpenGame(a, out _);
        var file = a[1];
        var offset = long.Parse(a[2]);
        var length = int.Parse(a[3]);
        using var data = Io.DataFile.Open(StreamingGraph.ResolveGamePath(game.Root, file));
        var bytes = data.Read(offset, length);
        for (var i = 0; i < bytes.Length; i += 16)
        {
            var line = string.Join(' ', bytes.Skip(i).Take(16).Select(b => b.ToString("x2")));
            Console.WriteLine($"{offset + i:x8}  {line}");
        }
        return 0;
    }

    /// <summary>Metadata-only listing of one group: object index, type and span layout.</summary>
    private static int GroupInfo(string[] a)
    {
        if (a.Length < 2) throw new ArgumentException("usage: group <gameDir> <groupId>");
        using var game = OpenGame(a, out _);
        var id = int.Parse(a[1]);
        var group = game.Graph.GetGroup(id);
        Console.WriteLine($"group {id}: objects={group.Types.Count} spans={group.Spans.Count} " +
                          $"locators={group.Locators.Count} subgroups={group.SubGroups.Count} linkStart={group.LinkStart}");
        foreach (var span in group.Spans)
            Console.WriteLine($"  span file={game.Graph.Files[span.FileIndex]} offset={span.Offset} length={span.Length}");
        for (var i = 0; i < group.Types.Count; i++)
        {
            var t = group.Types[i];
            var msg = t.Messages.Count > 0 ? " messages=" + string.Join("|", t.Messages) : "";
            Console.WriteLine($"  [{i}] {t.Name}{msg}");
        }
        return 0;
    }

    private static int Read(string[] a)    {
        if (a.Length < 2) throw new ArgumentException("usage: read <gameDir> <group>:<index>");
        using var game = OpenGame(a, out _);
        var id = ObjectId.Parse(a[1]);
        var type = game.ObjectType(id);
        Console.WriteLine($"object  : {id}");
        Console.WriteLine($"type    : {type.Name} (version {type.Version})");
        var obj = game.ReadObject(id, !Flag(a, "--no-subgroups"));
        if (Flag(a, "--json"))
        {
            var json = JsonExporter.Export(obj);
            if (Opt(a, "--out") is { } outPath) { File.WriteAllText(outPath, json); Console.WriteLine($"wrote {outPath}"); }
            else Console.WriteLine(json);
        }
        else
        {
            foreach (var attr in type.SerializedAttrs)
            {
                if (!obj.Fields.TryGetValue(attr.Name, out var v)) continue;
                Console.WriteLine($"  {attr.Name,-32} {Describe(v)}");
            }
        }
        return 0;
    }

    private static int Dump(string[] a)
    {
        if (a.Length < 2) throw new ArgumentException("usage: dump <gameDir> <TypeName> --out <dir>");
        using var game = OpenGame(a, out _);
        var report = Export.TypeExporter.Export(game, a[1], new Export.ExportOptions
        {
            OutputDirectory = Opt(a, "--out") ?? throw new ArgumentException("--out <dir> is required"),
            IncludeDerived = !Flag(a, "--exact"),
            ReadSubgroups = !Flag(a, "--no-subgroups"),
            Threads = OptInt(a, "--threads", Math.Min(4, Environment.ProcessorCount)),
            MaxMemoryBytes = (long)OptInt(a, "--max-memory-mb", 1536) * 1024 * 1024,
            Limit = OptInt(a, "--limit", int.MaxValue),
        }, Console.WriteLine);
        Console.WriteLine(report);
        foreach (var w in report.Warnings.Take(20)) Console.Error.WriteLine("  " + w);
        return 0;
    }

    private static int Refs(string[] a)
    {
        if (a.Length < 2) throw new ArgumentException("usage: refs <gameDir> <group>:<index> [--parents] [--groups g1,g2]");
        using var game = OpenGame(a, out _);
        var target = ObjectId.Parse(a[1]);
        var includeParents = Flag(a, "--parents");
        List<int>? extraGroups = null;
        if (Opt(a, "--groups") is { } gs)
            extraGroups = gs.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList();

        var targetType = game.ObjectType(target);
        Console.WriteLine($"target  : {target} ({targetType.Name})");
        if (includeParents)
        {
            var parents = ReferenceScanner.FindParentGroups(game.Graph, target.GroupId);
            Console.WriteLine($"parents : {(parents.Count > 0 ? string.Join(", ", parents) : "(none)")}");
        }

        var hits = ReferenceScanner.FindReferences(game, target, includeParents, extraGroups);
        foreach (var h in hits)
            Console.WriteLine($"  <- {h.SourceId,-14} ({h.SourceType}) .{h.FieldPath}");
        Console.WriteLine($"total references: {hits.Count}");
        return 0;
    }

    private static int Anims(string[] a)
    {
        if (a.Length < 2) throw new ArgumentException("usage: anims <gameDir> <group>:<index> [--json] [--out F]");
        using var game = OpenGame(a, out _);
        var id = ObjectId.Parse(a[1]);
        var typeName = game.ObjectType(id).Name;
        var jsonMode = Flag(a, "--json");
        var outPath = Opt(a, "--out");

        if (typeName == "DSSimpleAnimationComponentResource")
        {
            var info = AnimationInspector.InspectSimpleAnimationComponent(game, id);
            if (jsonMode || outPath is not null)
            {
                var json = JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true });
                if (outPath is not null) { File.WriteAllText(outPath, json); Console.WriteLine($"wrote {outPath}"); }
                else Console.WriteLine(json);
                return 0;
            }
            Console.WriteLine($"component : {info.ComponentId} ({info.Animations.Count} animations, EventMappings={info.EventMappingsId?.ToString() ?? "null"})");
            foreach (var anim in info.Animations)
            {
                var lbl = string.IsNullOrEmpty(anim.SummaryLabel) ? "-" : anim.SummaryLabel;
                Console.WriteLine($"  [{anim.Index,3}] {anim.Id,-13} skel={anim.SkeletonId?.ToString() ?? "-",-9} {anim.ApproxFrames,4}f {anim.ComputedDuration,6:F3}s {anim.LoopMode,-8} {lbl}");
            }
            return 0;
        }
        else
        {
            var anim = AnimationInspector.InspectAnimation(game, id);
            var refs = ReferenceScanner.FindReferences(game, id, includeParentGroups: false);
            if (jsonMode || outPath is not null)
            {
                var payload = new { Animation = anim, References = refs };
                var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
                if (outPath is not null) { File.WriteAllText(outPath, json); Console.WriteLine($"wrote {outPath}"); }
                else Console.WriteLine(json);
                return 0;
            }
            Console.WriteLine($"animation : {anim.Id} ({typeName})");
            Console.WriteLine($"skeleton  : {anim.SkeletonId}");
            Console.WriteLine($"duration  : {anim.ComputedDuration:F4}s ({anim.ApproxFrames} frames @ {anim.SampleRate:F2} fps, {anim.LoopMode})");
            Console.WriteLine($"events    : {anim.EventsId?.ToString() ?? "null"} ({anim.Events.Count} event(s))");
            foreach (var ev in anim.Events)
                Console.WriteLine($"  t={ev.StartTime:F3}s {ev.PayloadType} ({ev.PayloadId}) text={ev.Text ?? "-"} id={ev.EventId?.ToString() ?? "-"} sound={ev.SoundName ?? "-"}");
            Console.WriteLine($"referenced by ({refs.Count} in group {id.GroupId}):");
            foreach (var r in refs)
                Console.WriteLine($"  <- {r.SourceId,-14} ({r.SourceType}) .{r.FieldPath}");
            return 0;
        }
    }

    private static int ExeRtti(string[] a)
    {
        if (a.Length < 2) throw new ArgumentException("usage: exe-rtti <gameDir> <pattern> [--limit N]");
        var exePath = ResolveExePath(a[0]);
        var pattern = a[1];
        var limit = OptInt(a, "--limit", 50);
        var pe = new PeImage(exePath);
        var classes = MsvcRttiScanner.FindClasses(pe, pattern);
        var shown = 0;
        foreach (var c in classes)
        {
            if (shown++ >= limit) break;
            Console.WriteLine($"{c.DisplayName}  ({c.Vtables.Count} vtable(s))");
            foreach (var vt in c.Vtables)
                Console.WriteLine($"  vtable=0x{vt.VtableRva:x} (off=0x{vt.Offset:x}) funcs=[{string.Join(", ", vt.Functions.Take(8).Select(f => $"0x{f:x}"))}]");
        }
        Console.WriteLine($"total matching classes: {classes.Count}");
        return 0;
    }

    private static int ExeStates(string[] a)
    {
        if (a.Length < 2) throw new ArgumentException("usage: exe-states <gameDir> <statePrefix> [--vslot 0x68] [--cur-offset 0x9c] [--anim-comp G:I] [--json] [--out F]");
        var exePath = ResolveExePath(a[0]);
        var prefix = a[1];
        var vslot = OptInt(a, "--vslot", 0x68);
        var curOff = OptInt(a, "--cur-offset", 0x9C);
        var maxIdx = OptInt(a, "--max-index", 256);
        var depth = OptInt(a, "--depth", 2);

        var pe = new PeImage(exePath);
        var states = X64StateAnimAnalyzer.AnalyzeStatePrefix(pe, prefix, vslot, curOff, maxIdx, depth);

        AnimationInspector.SimpleAnimComponentInfo? animComp = null;
        if (Opt(a, "--anim-comp") is { } compStr)
        {
            using var game = OpenGame(a, out _);
            animComp = AnimationInspector.InspectSimpleAnimationComponent(game, ObjectId.Parse(compStr));
        }

        var jsonMode = Flag(a, "--json");
        var outPath = Opt(a, "--out");
        if (jsonMode || outPath is not null)
        {
            var json = JsonSerializer.Serialize(new { Prefix = prefix, States = states, AnimationComponent = animComp },
                new JsonSerializerOptions { WriteIndented = true });
            if (outPath is not null) { File.WriteAllText(outPath, json); Console.WriteLine($"wrote {outPath}"); }
            else Console.WriteLine(json);
            return 0;
        }

        Console.WriteLine($"exe    : {exePath}");
        Console.WriteLine($"prefix : {prefix} ({states.Count} state classes, vslot=0x{vslot:x}, curOffset=0x{curOff:x})");
        foreach (var s in states)
        {
            var play = s.PlayedIndices.Count > 0 ? string.Join(", ", s.PlayedIndices) : "-";
            var chk = s.CheckedIndices.Count > 0 ? string.Join(", ", s.CheckedIndices) : "-";
            Console.WriteLine($"  {s.StateName,-14} play=[{play}]  cmp=[{chk}]  dyn={s.DynamicCallCount}  helpers={s.FollowedHelpers.Count}");
            if (animComp is not null)
            {
                foreach (var idx in s.AllIndices)
                {
                    if (idx >= 0 && idx < animComp.Animations.Count)
                    {
                        var an = animComp.Animations[idx];
                        Console.WriteLine($"      [{idx,3}] {an.Id,-13} {an.ApproxFrames,4}f {an.ComputedDuration,6:F3}s  {an.SummaryLabel}");
                    }
                }
            }
        }
        return 0;
    }

    private static int OdradekMap(string[] a)
    {
        if (a.Length < 1) throw new ArgumentException("usage: odradek-map <gameDir> [--out F.json] [--md F.md]");
        var gameDir = a[0];
        var exePath = ResolveExePath(gameDir);

        using var game = OpenGame(a, out _);
        // Locate Odradek Arm and Body DSSimpleAnimationComponentResource dynamically via DSOdradekArmComponentResource / DSOdradekBodyComponentResource
        var armCompId = FindSimpleAnimSibling(game, "DSOdradekArmComponentResource")
            ?? throw new InvalidOperationException("Could not locate Odradek Arm DSSimpleAnimationComponentResource");
        var bodyCompId = FindSimpleAnimSibling(game, "DSOdradekBodyComponentResource")
            ?? throw new InvalidOperationException("Could not locate Odradek Body DSSimpleAnimationComponentResource");

        var armAnims = AnimationInspector.InspectSimpleAnimationComponent(game, armCompId);
        var bodyAnims = AnimationInspector.InspectSimpleAnimationComponent(game, bodyCompId);

        var pe = new PeImage(exePath);
        var armStates = X64StateAnimAnalyzer.AnalyzeStatePrefix(pe, "OdradekArmState", 0x68, 0x9C, armAnims.Animations.Count);
        var bodyStates = X64StateAnimAnalyzer.AnalyzeStatePrefix(pe, "OdradekBodyState", 0x68, 0x9C, bodyAnims.Animations.Count);

        // Extract Arm variant remapper pairs from DSOdradekArmComponent::vtable[+0x68] callees
        var armRemaps = new List<X64StateAnimAnalyzer.RemapEntry>();
        var armCls = MsvcRttiScanner.FindClasses(pe, "DSOdradekArmComponent@@", maxVfuncs: 20)
            .FirstOrDefault(c => c.DecoratedName == ".?AVDSOdradekArmComponent@@");
        if (armCls?.Vtables.FirstOrDefault(v => v.Offset == 0) is { } armVt && armVt.Functions.Count > 13)
        {
            var playAnimRva = armVt.Functions[13]; // +0x68
            foreach (var callee in X64StateAnimAnalyzer.FindDirectCallees(pe, playAnimRva))
                armRemaps.AddRange(X64StateAnimAnalyzer.ExtractStackRemapPairs(pe, callee, armAnims.Animations.Count));
        }

        var md = X64StateAnimAnalyzer.FormatOdradekMarkdownReport(armAnims, bodyAnims, armStates, bodyStates, armRemaps);

        if (Opt(a, "--md") is { } mdPath)
        {
            File.WriteAllText(mdPath, md);
            Console.WriteLine($"wrote {mdPath}");
        }
        if (Opt(a, "--out") is { } jsonPath)
        {
            var json = JsonSerializer.Serialize(new
            {
                ArmComponent = armAnims,
                BodyComponent = bodyAnims,
                ArmStates = armStates,
                BodyStates = bodyStates,
                ArmRemaps = armRemaps,
            }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(jsonPath, json);
            Console.WriteLine($"wrote {jsonPath}");
        }
        if (Opt(a, "--md") is null && Opt(a, "--out") is null)
            Console.WriteLine(md);

        return 0;
    }

    private static int ExportBundle(string[] a)
    {
        if (a.Length < 1) throw new ArgumentException("usage: export-bundle <gameDir> --out <dir> [--vgmstream <vgmstream-cli.exe>]");
        var gameDir = a[0];
        var outDir = Opt(a, "--out") ?? throw new ArgumentException("--out <dir> is required");
        var vgm = Opt(a, "--vgmstream");
        var exePath = ResolveExePath(gameDir);
        using var game = OpenGame(a, out _);
        OdradekBundleExporter.ExportBundle(game, exePath, outDir, vgm, Console.WriteLine);
        return 0;
    }

    private static ObjectId? FindSimpleAnimSibling(DecimaGame game, string componentTypeName)
    {
        var comp = game.FindObjects(componentTypeName, includeDerived: false).FirstOrDefault();
        if (comp.Type is null) return null;
        var refs = ReferenceScanner.FindReferences(game, comp.Id, includeParentGroups: false);
        foreach (var r in refs)
        {
            if (r.SourceType != "EntityResource") continue;
            var entity = game.ReadObject(r.SourceId, readSubgroups: false);
            foreach (var item in entity.GetList("EntityComponentResources"))
            {
                if (item is ObjectRef or && game.ObjectType(or.Id).Name == "DSSimpleAnimationComponentResource")
                    return or.Id;
            }
        }
        return null;
    }

    private static string ResolveExePath(string gameDirOrExe)
    {
        if (File.Exists(gameDirOrExe)) return gameDirOrExe;
        var candidate = Path.Combine(gameDirOrExe, "DS2.exe");
        if (File.Exists(candidate)) return candidate;
        throw new FileNotFoundException($"DS2.exe not found in {gameDirOrExe}");
    }

    private static string Describe(object? value) => value switch
    {
        null => "null",
        TypedObject t => t.Type.Name,
        ObjectRef r => r.ToString()!,
        UuidRef g => g.ToGuid().ToString("D"),
        EnumValue e => e.ToString(),
        string s => "\"" + (s.Length > 60 ? s[..60] + "..." : s) + "\"",
        Array array => $"[{array.Length}]",
        IReadOnlyList<object?> list => $"[{list.Count}]",
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "?",
    };
}
