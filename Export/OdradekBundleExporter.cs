using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Iced.Intel;
using OdradekSharp.Ds2;
using OdradekSharp.Exe;
using OdradekSharp.Rtti;

namespace OdradekSharp.Export;

/// <summary>
/// Exports a complete P0 (Odradek audio closure, visual/light/event closure, native DS2.exe state evidence)
/// and P1 (adjacent BB Pod + Ring Terminal metadata &amp; audio) bundle with a SHA256 manifest.
/// </summary>
public static class OdradekBundleExporter
{
    public sealed record ManifestEntry(
        int? ResourceGroup,
        int? ObjectIndex,
        string ResourceType,
        string SourceId,
        string SourcePath,
        string RefChain,
        string ExportPath,
        string Sha256,
        string Status,
        string Evidence,
        string UnresolvedReason);

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static void ExportBundle(
        DecimaGame game,
        string exePath,
        string outputDir,
        string? vgmstreamCliPath,
        Action<string>? log = null)
    {
        Directory.CreateDirectory(outputDir);
        var audioWemDir = Path.Combine(outputDir, "audio", "wem");
        var audioWavDir = Path.Combine(outputDir, "audio", "wav");
        var audioGraphDir = Path.Combine(outputDir, "audio_graph_json");
        var visualDir = Path.Combine(outputDir, "visual_event_resources");
        var stateDir = Path.Combine(outputDir, "native_state_evidence");
        var bbPodDir = Path.Combine(outputDir, "p1_adjacent", "bb_pod");
        var ringDir = Path.Combine(outputDir, "p1_adjacent", "ring_terminal");

        foreach (var d in new[] { audioWemDir, audioWavDir, audioGraphDir, visualDir, stateDir, bbPodDir, ringDir })
            Directory.CreateDirectory(d);

        var manifest = new List<ManifestEntry>();
        var exportedJsonSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Helper to write a TypedObject as byte-identical JSON and record in manifest
        string ExportObjectJson(ObjectId id, string targetDir, string refChain, string evidence = "exact_reference")
        {
            var typeName = game.ObjectType(id).Name;
            var fileName = $"{typeName}_{id.GroupId}_{id.ObjectIndex}.json";
            var absPath = Path.Combine(targetDir, fileName);
            var relPath = Path.GetRelativePath(outputDir, absPath).Replace('\\', '/');
            if (exportedJsonSet.Add(relPath))
            {
                var obj = game.ReadObject(id, readSubgroups: false);
                var json = JsonExporter.Export(obj);
                File.WriteAllText(absPath, json, Utf8NoBom);
                manifest.Add(new ManifestEntry(
                    id.GroupId, id.ObjectIndex, typeName, id.ToString(),
                    $"streaming_graph:{id}", refChain, relPath, Sha256File(absPath),
                    "exported", evidence, ""));
            }
            return relPath;
        }

        // ============================================================
        // 0. Locate Odradek core seeds dynamically
        // ============================================================
        log?.Invoke("=== Locating Odradek core entities & components ===");
        var armCompId = game.FindObjects("DSOdradekArmComponentResource", false).First().Id;
        var bodyCompId = game.FindObjects("DSOdradekBodyComponentResource", false).First().Id;
        var configId = game.FindObjects("DSPlayerOdradekConfig", false).FirstOrDefault().Id;

        var armEntityId = FindOwnerEntity(game, armCompId);
        var bodyEntityId = FindOwnerEntity(game, bodyCompId);
        var armSimpleAnimId = FindSiblingComponent(game, armEntityId, "DSSimpleAnimationComponentResource");
        var bodySimpleAnimId = FindSiblingComponent(game, bodyEntityId, "DSSimpleAnimationComponentResource");

        log?.Invoke($"  ArmEntity={armEntityId}, ArmComp={armCompId}, ArmSimpleAnim={armSimpleAnimId}");
        log?.Invoke($"  BodyEntity={bodyEntityId}, BodyComp={bodyCompId}, BodySimpleAnim={bodySimpleAnimId}, Config={configId}");

        // ============================================================
        // 1. Load all 74 WwiseBankResource objects for HIRC + DIDX resolution
        // ============================================================
        var bankParser = WwiseBankParser.LoadAllBanks(game, log);

        // ============================================================
        // 2. Collect ALL P0 Odradek audio cues (animation-driven + equipment-driven)
        // ============================================================
        log?.Invoke("=== P0.1: Collecting Odradek audio dependency closure ===");
        var audioCues = new List<Dictionary<string, object?>>();
        var unresolvedAudio = new List<Dictionary<string, object?>>();
        var allNeededWemIds = new HashSet<uint>();
        var visitedGraphSounds = new HashSet<ObjectId>();

        // 2A. Animation-driven Sound events (Arm 93 + Body 64)
        var armAnims = AnimationInspector.InspectSimpleAnimationComponent(game, armSimpleAnimId);
        var bodyAnims = AnimationInspector.InspectSimpleAnimationComponent(game, bodySimpleAnimId);

        // Also build EventID -> GraphSoundResource ObjectId map from both MorphemeEventMappingsResource
        var eventIdToSoundObj = new Dictionary<int, ObjectId>();
        void LoadEventMappings(ObjectId? mapId, string label)
        {
            if (!mapId.HasValue) return;
            ExportObjectJson(mapId.Value, audioGraphDir, $"{label}.EventMappings");
            var obj = game.ReadObject(mapId.Value, readSubgroups: false);
            foreach (var item in obj.GetList("SoundEventMappings"))
            {
                if (item is TypedObject m && m["ID"] is int eid && m["Sound"] is ObjectRef sr)
                    eventIdToSoundObj[eid] = sr.Id;
            }
        }
        LoadEventMappings(armAnims.EventMappingsId, $"ArmSimpleAnim({armSimpleAnimId})");
        LoadEventMappings(bodyAnims.EventMappingsId, $"BodySimpleAnim({bodySimpleAnimId})");

        void ProcessAnimListAudio(string role, AnimationInspector.SimpleAnimComponentInfo compInfo)
        {
            foreach (var anim in compInfo.Animations)
            {
                if (!anim.EventsId.HasValue) continue;
                var evRes = game.ReadObject(anim.EventsId.Value, readSubgroups: false);
                foreach (var item in evRes.GetList("Events"))
                {
                    if (item is not TypedObject evObj || evObj["Payload"] is not ObjectRef pr) continue;
                    var payload = game.ReadObject(pr.Id, readSubgroups: false);
                    if (payload.Type.Name != "SkeletonAnimationEventSound") continue;

                    var startTime = evObj["StartTime"] is float sf ? sf : 0f;
                    int? eventId = payload["EventID"] is int eid ? eid : null;
                    ObjectId? soundObjId = payload["Sound"] is ObjectRef sr ? sr.Id : null;
                    if (!soundObjId.HasValue && eventId.HasValue && eventIdToSoundObj.TryGetValue(eventId.Value, out var mapped))
                        soundObjId = mapped;

                    var refChain = $"{role}[{anim.Index}]({anim.Id}) -> Events({anim.EventsId}) -> Payload({pr.Id})";
                    ExportObjectJson(pr.Id, audioGraphDir, refChain);

                    if (soundObjId.HasValue)
                    {
                        var cueEntry = TraceGraphSound(
                            game, bankParser, soundObjId.Value,
                            category: "animation_driven",
                            ownerRole: role,
                            animId: anim.Id.ToString(),
                            animIndex: anim.Index,
                            eventTime: startTime,
                            eventPayloadId: pr.Id.ToString(),
                            eventId: eventId,
                            refChain: $"{refChain} -> Sound({soundObjId.Value})",
                            audioGraphDir: audioGraphDir,
                            exportJson: ExportObjectJson,
                            neededWems: allNeededWemIds,
                            unresolvedList: unresolvedAudio);
                        audioCues.Add(cueEntry);
                        visitedGraphSounds.Add(soundObjId.Value);
                    }
                    else
                    {
                        unresolvedAudio.Add(new Dictionary<string, object?>
                        {
                            ["source_id"] = pr.Id.ToString(),
                            ["ref_chain"] = refChain,
                            ["event_id"] = eventId,
                            ["status"] = "unresolved",
                            ["evidence"] = "exact_reference",
                            ["unresolved_reason"] = "SkeletonAnimationEventSound has null Sound ref and EventID not found in MorphemeEventMappingsResource",
                        });
                    }
                }
            }
        }

        ProcessAnimListAudio("arm", armAnims);
        ProcessAnimListAudio("body", bodyAnims);

        // 2B. Equipment-level / non-animation-driven Odradek audio cues
        // Walk ArmEntity, BodyEntity, ArmComp, BodyComp, Config, and their NodeGraphs for any GraphSoundResource / WwiseID
        var equipAudioSeeds = new List<(string Label, ObjectId Id)>
        {
            ("OdradekArmEntity", armEntityId),
            ("OdradekBodyEntity", bodyEntityId),
            ("DSOdradekArmComponentResource", armCompId),
            ("DSOdradekBodyComponentResource", bodyCompId),
        };
        if (configId.GroupId != 0)
            equipAudioSeeds.Add(("DSPlayerOdradekConfig", configId));

        // Add all components on ArmEntity and BodyEntity
        foreach (var (entLabel, entId) in new[] { ("ArmEntity", armEntityId), ("BodyEntity", bodyEntityId) })
        {
            var ent = game.ReadObject(entId, readSubgroups: false);
            foreach (var item in ent.GetList("EntityComponentResources"))
            {
                if (item is ObjectRef cr)
                {
                    var tn = game.ObjectType(cr.Id).Name;
                    if (tn.Contains("Sound", StringComparison.OrdinalIgnoreCase) ||
                        tn.Contains("NodeGraph", StringComparison.OrdinalIgnoreCase) ||
                        tn.Contains("Odradek", StringComparison.OrdinalIgnoreCase))
                    {
                        equipAudioSeeds.Add(($"{entLabel}.{tn}", cr.Id));
                    }
                }
            }
        }

        // Also include all GraphSoundResources in MorphemeEventMappingsResource that weren't hit by an animation event
        foreach (var kv in eventIdToSoundObj)
        {
            if (!visitedGraphSounds.Contains(kv.Value))
                equipAudioSeeds.Add(($"MorphemeEventMapping(ID={kv.Key})", kv.Value));
        }

        var discoveredEquipSounds = new List<(string Chain, ObjectId SoundOrWwiseId, string Kind)>();
        var walkedAudioDiscovery = new HashSet<ObjectId>();
        foreach (var (lbl, sid) in equipAudioSeeds)
            DiscoverAudioRefsRecursive(game, sid, lbl, depth: 0, maxDepth: 4, walkedAudioDiscovery, discoveredEquipSounds);

        foreach (var (chain, targetId, kind) in discoveredEquipSounds)
        {
            if (kind == "GraphSoundResource")
            {
                if (!visitedGraphSounds.Add(targetId)) continue;
                var cue = TraceGraphSound(
                    game, bankParser, targetId,
                    category: "equipment_non_animation",
                    ownerRole: "odradek_equipment",
                    animId: null, animIndex: null, eventTime: null, eventPayloadId: null, eventId: null,
                    refChain: chain,
                    audioGraphDir: audioGraphDir,
                    exportJson: ExportObjectJson,
                    neededWems: allNeededWemIds,
                    unresolvedList: unresolvedAudio);
                audioCues.Add(cue);
            }
            else if (kind == "WwiseID")
            {
                var cue = TraceDirectWwiseId(
                    game, bankParser, targetId,
                    category: "equipment_non_animation_direct_wwise",
                    refChain: chain,
                    audioGraphDir: audioGraphDir,
                    exportJson: ExportObjectJson,
                    neededWems: allNeededWemIds,
                    unresolvedList: unresolvedAudio);
                audioCues.Add(cue);
            }
        }

        // ============================================================
        // 3. P0.2: Visual / Light / Emission / Non-Sound Event Closure
        // ============================================================
        log?.Invoke("=== P0.2: Exporting visual / light / emission / non-sound event closure ===");
        var visualEntries = new List<Dictionary<string, object?>>();
        var visualWalked = new HashSet<ObjectId>();

        void ExportVisualTree(ObjectId id, string chain, int depth, int maxDepth)
        {
            if (depth > maxDepth || !visualWalked.Add(id)) return;
            var tname = game.ObjectType(id).Name;
            // Skip huge geometry/texture/animation binary blobs so bundle stays focused on light/config/event resources
            if (tname is "SkeletonAnimationResource" or "SkinnedModelResource" or "RegularSkinnedMeshResource"
                or "StaticMeshResource" or "Texture" or "VertexArrayResource" or "IndexArrayResource"
                or "ShaderResource" or "DataBufferResource" or "WwiseBankResource" or "WwiseWemResource")
                return;

            ExportObjectJson(id, visualDir, chain);
            var obj = game.ReadObject(id, readSubgroups: false);

            var childRefs = new List<(string Path, ObjectId Target)>();
            CollectDirectObjectRefs(obj, "", childRefs);
            foreach (var (fpath, target) in childRefs)
            {
                var ct = game.ObjectType(target).Name;
                if (ct.Contains("Light", StringComparison.OrdinalIgnoreCase) ||
                    ct.Contains("Color", StringComparison.OrdinalIgnoreCase) ||
                    ct.Contains("Curve", StringComparison.OrdinalIgnoreCase) ||
                    ct.Contains("Gradient", StringComparison.OrdinalIgnoreCase) ||
                    ct.Contains("Effect", StringComparison.OrdinalIgnoreCase) ||
                    ct.Contains("Odradek", StringComparison.OrdinalIgnoreCase) ||
                    ct.Contains("Visibility", StringComparison.OrdinalIgnoreCase) ||
                    ct.Contains("Alpha", StringComparison.OrdinalIgnoreCase) ||
                    ct.Contains("Event", StringComparison.OrdinalIgnoreCase) ||
                    ct.Contains("Rumble", StringComparison.OrdinalIgnoreCase))
                {
                    ExportVisualTree(target, $"{chain}.{fpath}", depth + 1, maxDepth);
                }
            }
        }

        ExportVisualTree(armEntityId, "OdradekArmEntity", 0, 3);
        ExportVisualTree(bodyEntityId, "OdradekBodyEntity", 0, 3);
        ExportVisualTree(armCompId, "DSOdradekArmComponentResource", 0, 3);
        ExportVisualTree(bodyCompId, "DSOdradekBodyComponentResource", 0, 3);
        if (configId.GroupId != 0)
            ExportVisualTree(configId, "DSPlayerOdradekConfig", 0, 3);

        // Record light config summary from DSOdradekBodyComponentResource
        var bodyCompObj = game.ReadObject(bodyCompId, readSubgroups: false);
        var lightConfigSummary = new Dictionary<string, object?>
        {
            ["component_id"] = bodyCompId.ToString(),
            ["ManualLight"] = bodyCompObj["ManualLight"]?.ToString(),
            ["Nir2ManualLight"] = bodyCompObj["Nir2ManualLight"]?.ToString(),
            ["LightColorDefault"] = bodyCompObj["LightColorDefault"] is TypedObject cd ? cd.Fields : null,
            ["LightIntensityDefault"] = bodyCompObj["LightIntensityDefault"],
            ["LightColorWarning"] = bodyCompObj["LightColorWarning"] is TypedObject cw ? cw.Fields : null,
            ["LightIntensityWarning"] = bodyCompObj["LightIntensityWarning"],
            ["LightIntensityLightOn"] = bodyCompObj["LightIntensityLightOn"],
            ["evidence"] = "exact_reference",
        };

        // Collect all non-Sound animation events (Text, Tag, Sync, Payload) on Arm & Body animations
        void ProcessVisualEvents(string role, AnimationInspector.SimpleAnimComponentInfo compInfo)
        {
            foreach (var anim in compInfo.Animations)
            {
                if (!anim.EventsId.HasValue) continue;
                var evRes = game.ReadObject(anim.EventsId.Value, readSubgroups: false);
                var evList = evRes.GetList("Events");
                var syncList = evRes.GetList("SyncTrack");

                if (evList.Count > 0 || syncList.Count > 0)
                    ExportObjectJson(anim.EventsId.Value, visualDir, $"{role}[{anim.Index}]({anim.Id}).Events");

                foreach (var item in evList)
                {
                    if (item is not TypedObject evObj || evObj["Payload"] is not ObjectRef pr) continue;
                    var payload = game.ReadObject(pr.Id, readSubgroups: false);
                    if (payload.Type.Name == "SkeletonAnimationEventSound") continue;

                    var chain = $"{role}[{anim.Index}]({anim.Id}) -> Events({anim.EventsId}) -> Payload({pr.Id})";
                    var expPath = ExportObjectJson(pr.Id, visualDir, chain);

                    visualEntries.Add(new Dictionary<string, object?>
                    {
                        ["role"] = role,
                        ["anim_index"] = anim.Index,
                        ["anim_id"] = anim.Id.ToString(),
                        ["start_time"] = evObj["StartTime"],
                        ["duration"] = evObj["Duration"],
                        ["payload_id"] = pr.Id.ToString(),
                        ["payload_type"] = payload.Type.Name,
                        ["label_or_text"] = payload.Get<string>("Label") ?? payload.Get<string>("Text") ?? payload.Get<string>("Tag") ?? payload.Get<string>("Name"),
                        ["export_path"] = expPath,
                        ["evidence"] = "exact_reference",
                        ["status"] = "exported",
                    });
                }

                if (syncList.Count > 0)
                {
                    visualEntries.Add(new Dictionary<string, object?>
                    {
                        ["role"] = role,
                        ["anim_index"] = anim.Index,
                        ["anim_id"] = anim.Id.ToString(),
                        ["payload_type"] = "SyncTrack",
                        ["sync_count"] = syncList.Count,
                        ["evidence"] = "exact_reference",
                        ["status"] = "exported",
                    });
                }
            }
        }
        ProcessVisualEvents("arm", armAnims);
        ProcessVisualEvents("body", bodyAnims);

        // ============================================================
        // 4. P1: Adjacent Equipment (BB Pod + Ring Terminal)
        // ============================================================
        log?.Invoke("=== P1: Collecting adjacent equipment (BB Pod & Ring Terminal) ===");
        var bbPodSummary = ExportAdjacentEquipment(
            game, bankParser, "DSBBPodComponentResource", "p1_bb_pod", bbPodDir, audioGraphDir,
            ExportObjectJson, allNeededWemIds, audioCues, unresolvedAudio, log);
        var ringSummary = ExportAdjacentEquipment(
            game, bankParser, "DSRingTerminalComponentResource", "p1_ring_terminal", ringDir, audioGraphDir,
            ExportObjectJson, allNeededWemIds, audioCues, unresolvedAudio, log);

        // ============================================================
        // 5. Extract all needed WEMs (deduplicated) and decode to WAV via vgmstream-cli
        // ============================================================
        log?.Invoke($"=== Extracting {allNeededWemIds.Count} unique WEM leaves ===");
        bankParser.IndexLooseWemsForIds(game, allNeededWemIds, log);

        var wemToExport = new Dictionary<uint, (string WemRel, string WavRel, string Status, string SourceDesc, string Err)>();
        var decodedOk = 0;
        var decodedFail = 0;
        var missingWem = 0;

        foreach (var mid in allNeededWemIds.OrderBy(x => x))
        {
            if (!bankParser.TryExtractWemBytes(game, mid, out var wemBytes, out var srcDesc))
            {
                missingWem++;
                wemToExport[mid] = ("", "", "unresolved", "", "WEM media ID not found in any WwiseBankResource DIDX/DATA or WwiseWemResource");
                unresolvedAudio.Add(new Dictionary<string, object?>
                {
                    ["source_id"] = $"wem:{mid}",
                    ["status"] = "unresolved",
                    ["evidence"] = "exact_reference",
                    ["unresolved_reason"] = "WEM media ID not found in any mounted bank or WwiseWemResource",
                });
                continue;
            }

            var wemPath = Path.Combine(audioWemDir, $"{mid}.wem");
            File.WriteAllBytes(wemPath, wemBytes);
            var wemRel = Path.GetRelativePath(outputDir, wemPath).Replace('\\', '/');
            manifest.Add(new ManifestEntry(
                null, null, "WwiseWemAudio", $"wem:{mid}", srcDesc, $"wem:{mid}",
                wemRel, Sha256File(wemPath), "exported", "exact_reference", ""));

            var wavRel = "";
            var status = "exported_wem_only";
            var err = "";
            if (!string.IsNullOrEmpty(vgmstreamCliPath) && File.Exists(vgmstreamCliPath))
            {
                var wavPath = Path.Combine(audioWavDir, $"{mid}.wav");
                var (ok, stderr) = RunVgmstream(vgmstreamCliPath, wemPath, wavPath);
                if (ok && File.Exists(wavPath))
                {
                    decodedOk++;
                    wavRel = Path.GetRelativePath(outputDir, wavPath).Replace('\\', '/');
                    status = "decoded_wav";
                    manifest.Add(new ManifestEntry(
                        null, null, "DecodedWavAudio", $"wem:{mid}", srcDesc, $"wem:{mid} -> vgmstream",
                        wavRel, Sha256File(wavPath), "exported", "exact_reference", ""));
                }
                else
                {
                    decodedFail++;
                    err = stderr;
                    status = "wem_decode_failed";
                }
            }
            wemToExport[mid] = (wemRel, wavRel, status, srcDesc, err);
        }

        // Backfill exported_wem / exported_wav paths into audioCues
        foreach (var cue in audioCues)
        {
            if (cue.TryGetValue("leaves", out var lvObj) && lvObj is List<Dictionary<string, object?>> leaves)
            {
                foreach (var lf in leaves)
                {
                    if (lf["wem_id"] is uint mid && wemToExport.TryGetValue(mid, out var info))
                    {
                        lf["exported_wem"] = info.WemRel;
                        lf["exported_wav"] = info.WavRel;
                        lf["audio_source"] = info.SourceDesc;
                        lf["status"] = info.Status;
                        if (!string.IsNullOrEmpty(info.Err)) lf["decode_error"] = info.Err;
                    }
                }
            }
        }

        log?.Invoke($"WEM extraction complete: total={allNeededWemIds.Count}, decoded_wav={decodedOk}, decode_fail={decodedFail}, missing={missingWem}");

        // ============================================================
        // 6. P0.3: Native DS2.exe State Analysis Evidence (with Iced disassembly)
        // ============================================================
        log?.Invoke("=== P0.3: Exporting native DS2.exe state analysis evidence ===");
        var pe = new PeImage(exePath);
        var armStates = X64StateAnimAnalyzer.AnalyzeStatePrefix(pe, "OdradekArmState", 0x68, 0x9C, armAnims.Animations.Count);
        var bodyStates = X64StateAnimAnalyzer.AnalyzeStatePrefix(pe, "OdradekBodyState", 0x68, 0x9C, bodyAnims.Animations.Count);

        var armRemaps = new List<X64StateAnimAnalyzer.RemapEntry>();
        var armCls = MsvcRttiScanner.FindClasses(pe, "DSOdradekArmComponent@@", maxVfuncs: 20)
            .FirstOrDefault(c => c.DecoratedName == ".?AVDSOdradekArmComponent@@");
        if (armCls?.Vtables.FirstOrDefault(v => v.Offset == 0) is { } armVt && armVt.Functions.Count > 13)
        {
            var playAnimRva = armVt.Functions[13];
            foreach (var callee in X64StateAnimAnalyzer.FindDirectCallees(pe, playAnimRva))
                armRemaps.AddRange(X64StateAnimAnalyzer.ExtractStackRemapPairs(pe, callee, armAnims.Animations.Count));
        }

        var nativeEvidence = BuildNativeStateEvidence(pe, exePath, armStates, bodyStates, armRemaps);

        // ============================================================
        // 7. Write summary JSONs & Manifest
        // ============================================================
        void WriteJsonArtifact(string relPath, object payload, string rType, string evidence = "exact_reference")
        {
            var abs = Path.Combine(outputDir, relPath);
            Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
            File.WriteAllText(abs, JsonSerializer.Serialize(payload, JsonOpts), Utf8NoBom);
            manifest.Add(new ManifestEntry(
                null, null, rType, relPath, "OdradekSharp.OdradekBundleExporter", relPath,
                relPath.Replace('\\', '/'), Sha256File(abs), "exported", evidence, ""));
        }

        WriteJsonArtifact("audio_event_map.json", new
        {
            generated_utc = DateTime.UtcNow.ToString("O"),
            summary = new
            {
                total_cues = audioCues.Count,
                unique_wem_ids = allNeededWemIds.Count,
                decoded_wav = decodedOk,
                decode_failed = decodedFail,
                missing_wem = missingWem,
                unresolved_refs = unresolvedAudio.Count,
            },
            cues = audioCues,
        }, "AudioEventMap");

        WriteJsonArtifact("unresolved_audio_refs.json", new
        {
            count = unresolvedAudio.Count,
            items = unresolvedAudio,
        }, "UnresolvedAudioRefs");

        WriteJsonArtifact("visual_event_map.json", new
        {
            light_config = lightConfigSummary,
            config_resource_id = configId.GroupId != 0 ? configId.ToString() : null,
            events = visualEntries,
        }, "VisualEventMap");

        WriteJsonArtifact("native_state_evidence/native_state_evidence.json", nativeEvidence, "NativeStateEvidence", "code_inference");
        WriteJsonArtifact("p1_adjacent/bb_pod_summary.json", bbPodSummary, "AdjacentEquipmentSummary");
        WriteJsonArtifact("p1_adjacent/ring_terminal_summary.json", ringSummary, "AdjacentEquipmentSummary");

        // Write manifest.json last
        var manifestPath = Path.Combine(outputDir, "manifest.json");
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            generated_utc = DateTime.UtcNow.ToString("O"),
            entry_count = manifest.Count,
            entries = manifest,
        }, JsonOpts), Utf8NoBom);

        log?.Invoke($"Bundle export complete: {outputDir} ({manifest.Count} manifest entries)");
    }

    private static Dictionary<string, object?> TraceGraphSound(
        DecimaGame game,
        WwiseBankParser bankParser,
        ObjectId soundObjId,
        string category,
        string ownerRole,
        string? animId,
        int? animIndex,
        float? eventTime,
        string? eventPayloadId,
        int? eventId,
        string refChain,
        string audioGraphDir,
        Func<ObjectId, string, string, string, string> exportJson,
        HashSet<uint> neededWems,
        List<Dictionary<string, object?>> unresolvedList)
    {
        var gsExp = exportJson(soundObjId, audioGraphDir, refChain, "exact_reference");
        var gs = game.ReadObject(soundObjId, readSubgroups: false);
        var resourceName = gs.Get<string>("ResourceName") ?? "";

        var scope = "odradek_exclusive";
        if (resourceName.Contains("_bb_", StringComparison.OrdinalIgnoreCase) ||
            resourceName.Contains("_ui_", StringComparison.OrdinalIgnoreCase) ||
            resourceName.Contains("_hud_", StringComparison.OrdinalIgnoreCase))
            scope = "shared_bb_or_hud";

        var downstreamChain = new List<string> { $"GraphSoundResource({soundObjId}:{resourceName})" };
        var wwiseIds = new List<(ObjectId Id, uint EventId)>();

        if (gs["GraphProgram"] is ObjectRef gpRef)
        {
            exportJson(gpRef.Id, audioGraphDir, $"{refChain}.GraphProgram", "exact_reference");
            downstreamChain.Add($"GraphProgramResource({gpRef.Id})");
            var gp = game.ReadObject(gpRef.Id, readSubgroups: false);
            if (gp["ExposedDataResource"] is ObjectRef edRef)
            {
                exportJson(edRef.Id, audioGraphDir, $"{refChain}.GraphProgram.ExposedDataResource", "exact_reference");
                downstreamChain.Add($"NodeConstantsResource({edRef.Id})");
                var nc = game.ReadObject(edRef.Id, readSubgroups: false);
                var refs = new List<(string Path, ObjectId Target)>();
                CollectDirectObjectRefs(nc, "", refs);
                foreach (var (p, tgt) in refs)
                {
                    var ct = game.ObjectType(tgt).Name;
                    if (ct == "WwiseID")
                    {
                        exportJson(tgt, audioGraphDir, $"{refChain}.ExposedDataResource.{p}", "exact_reference");
                        var widObj = game.ReadObject(tgt, readSubgroups: false);
                        if (widObj["Id"] is int rawId)
                        {
                            var uid = unchecked((uint)rawId);
                            wwiseIds.Add((tgt, uid));
                            downstreamChain.Add($"WwiseID({tgt},id={uid})");
                        }
                    }
                    else if (ct is "SoundGroup" or "WwiseBankResource")
                    {
                        if (ct == "SoundGroup")
                            exportJson(tgt, audioGraphDir, $"{refChain}.ExposedDataResource.{p}", "exact_reference");
                    }
                }
            }
        }

        var leavesOut = new List<Dictionary<string, object?>>();
        foreach (var (widObjId, uid) in wwiseIds)
        {
            var resolved = bankParser.ResolveEvent(uid);
            if (resolved.Count == 0)
            {
                unresolvedList.Add(new Dictionary<string, object?>
                {
                    ["source_id"] = widObjId.ToString(),
                    ["wwise_event_id"] = uid,
                    ["resource_name"] = resourceName,
                    ["ref_chain"] = $"{refChain} -> WwiseID({widObjId})",
                    ["status"] = "unresolved",
                    ["evidence"] = "exact_reference",
                    ["unresolved_reason"] = "Wwise Event ID not found in any mounted WwiseBankResource HIRC Play action",
                });
            }
            foreach (var leaf in resolved)
            {
                neededWems.Add(leaf.SourceId);
                leavesOut.Add(new Dictionary<string, object?>
                {
                    ["wwise_event_id"] = uid,
                    ["bank_object_id"] = leaf.BankObjectId.ToString(),
                    ["bank_id"] = leaf.BankId,
                    ["sound_hirc_id"] = leaf.SoundHircId,
                    ["wem_id"] = leaf.SourceId,
                    ["stream_type"] = leaf.StreamType,
                    ["hirc_chain"] = leaf.HircChain,
                    ["sound_params"] = leaf.SoundParams,
                    ["container_params"] = leaf.ContainerParams,
                });
            }
        }

        return new Dictionary<string, object?>
        {
            ["category"] = category,
            ["scope"] = scope,
            ["owner_role"] = ownerRole,
            ["animation_resource"] = animId,
            ["animation_index"] = animIndex,
            ["event_time"] = eventTime,
            ["event_payload"] = eventPayloadId,
            ["event_id"] = eventId,
            ["graph_sound_id"] = soundObjId.ToString(),
            ["resource_name"] = resourceName,
            ["graph_sound_json"] = gsExp,
            ["default_volume"] = gs["DefaultVolume"],
            ["default_looping"] = gs["DefaultLooping"],
            ["min_dist"] = gs["MinDist"],
            ["max_dist"] = gs["MaxDist"],
            ["spatialized_type"] = gs["SoundSpacializedType"]?.ToString(),
            ["ref_chain"] = refChain,
            ["downstream_resource_chain"] = downstreamChain,
            ["leaves"] = leavesOut,
            ["evidence"] = "exact_reference",
            ["status"] = leavesOut.Count > 0 ? "resolved" : "unresolved",
        };
    }

    private static Dictionary<string, object?> TraceDirectWwiseId(
        DecimaGame game,
        WwiseBankParser bankParser,
        ObjectId widObjId,
        string category,
        string refChain,
        string audioGraphDir,
        Func<ObjectId, string, string, string, string> exportJson,
        HashSet<uint> neededWems,
        List<Dictionary<string, object?>> unresolvedList)
    {
        exportJson(widObjId, audioGraphDir, refChain, "exact_reference");
        var widObj = game.ReadObject(widObjId, readSubgroups: false);
        var uid = widObj["Id"] is int rawId ? unchecked((uint)rawId) : 0u;
        var resolved = bankParser.ResolveEvent(uid);
        var leavesOut = new List<Dictionary<string, object?>>();
        if (resolved.Count == 0)
        {
            unresolvedList.Add(new Dictionary<string, object?>
            {
                ["source_id"] = widObjId.ToString(),
                ["wwise_event_id"] = uid,
                ["ref_chain"] = refChain,
                ["status"] = "unresolved",
                ["evidence"] = "exact_reference",
                ["unresolved_reason"] = "Direct WwiseID not found in any mounted WwiseBankResource HIRC Play action",
            });
        }
        foreach (var leaf in resolved)
        {
            neededWems.Add(leaf.SourceId);
            leavesOut.Add(new Dictionary<string, object?>
            {
                ["wwise_event_id"] = uid,
                ["bank_object_id"] = leaf.BankObjectId.ToString(),
                ["bank_id"] = leaf.BankId,
                ["sound_hirc_id"] = leaf.SoundHircId,
                ["wem_id"] = leaf.SourceId,
                ["stream_type"] = leaf.StreamType,
                ["hirc_chain"] = leaf.HircChain,
                ["sound_params"] = leaf.SoundParams,
                ["container_params"] = leaf.ContainerParams,
            });
        }
        return new Dictionary<string, object?>
        {
            ["category"] = category,
            ["scope"] = "odradek_exclusive",
            ["wwise_id_object"] = widObjId.ToString(),
            ["wwise_event_id"] = uid,
            ["ref_chain"] = refChain,
            ["leaves"] = leavesOut,
            ["evidence"] = "exact_reference",
            ["status"] = leavesOut.Count > 0 ? "resolved" : "unresolved",
        };
    }

    private static Dictionary<string, object?> ExportAdjacentEquipment(
        DecimaGame game,
        WwiseBankParser bankParser,
        string componentTypeName,
        string label,
        string targetDir,
        string audioGraphDir,
        Func<ObjectId, string, string, string, string> exportJson,
        HashSet<uint> neededWems,
        List<Dictionary<string, object?>> audioCues,
        List<Dictionary<string, object?>> unresolvedAudio,
        Action<string>? log)
    {
        var found = game.FindObjects(componentTypeName, includeDerived: false).ToList();
        if (found.Count == 0)
            return new Dictionary<string, object?> { ["component_type"] = componentTypeName, ["status"] = "not_found" };

        var compId = found[0].Id;
        exportJson(compId, targetDir, label, "exact_reference");

        ObjectId? entityId = null;
        try { entityId = FindOwnerEntity(game, compId); } catch { }

        var siblings = new List<Dictionary<string, object?>>();
        var animSummaries = new List<object>();
        var discoveredAudio = new List<(string Chain, ObjectId Target, string Kind)>();
        var walked = new HashSet<ObjectId>();

        DiscoverAudioRefsRecursive(game, compId, label, 0, 4, walked, discoveredAudio);

        if (entityId.HasValue)
        {
            exportJson(entityId.Value, targetDir, $"{label}.Entity", "exact_reference");
            var ent = game.ReadObject(entityId.Value, readSubgroups: false);
            foreach (var item in ent.GetList("EntityComponentResources"))
            {
                if (item is not ObjectRef cr) continue;
                var tn = game.ObjectType(cr.Id).Name;
                siblings.Add(new Dictionary<string, object?> { ["id"] = cr.Id.ToString(), ["type"] = tn });
                if (tn == "DSSimpleAnimationComponentResource")
                {
                    exportJson(cr.Id, targetDir, $"{label}.SimpleAnim", "exact_reference");
                    var sinfo = AnimationInspector.InspectSimpleAnimationComponent(game, cr.Id);
                    animSummaries.Add(sinfo);
                }
                else if (tn.Contains("Sound", StringComparison.OrdinalIgnoreCase) ||
                         tn.Contains("NodeGraph", StringComparison.OrdinalIgnoreCase) ||
                         tn.Contains("Light", StringComparison.OrdinalIgnoreCase) ||
                         tn.Contains("Shader", StringComparison.OrdinalIgnoreCase) ||
                         tn.Contains("BBPod", StringComparison.OrdinalIgnoreCase) ||
                         tn.Contains("Terminal", StringComparison.OrdinalIgnoreCase))
                {
                    exportJson(cr.Id, targetDir, $"{label}.{tn}", "exact_reference");
                    DiscoverAudioRefsRecursive(game, cr.Id, $"{label}.{tn}", 0, 4, walked, discoveredAudio);
                }
            }
        }

        var cueCount = 0;
        var seenSounds = new HashSet<ObjectId>();
        foreach (var (chain, tid, kind) in discoveredAudio)
        {
            if (kind == "GraphSoundResource" && seenSounds.Add(tid))
            {
                cueCount++;
                audioCues.Add(TraceGraphSound(
                    game, bankParser, tid, label, label, null, null, null, null, null,
                    chain, audioGraphDir, exportJson, neededWems, unresolvedAudio));
            }
        }

        log?.Invoke($"  {label}: comp={compId}, entity={entityId}, siblings={siblings.Count}, audio_cues={cueCount}");
        return new Dictionary<string, object?>
        {
            ["component_type"] = componentTypeName,
            ["component_id"] = compId.ToString(),
            ["entity_id"] = entityId?.ToString(),
            ["siblings"] = siblings,
            ["simple_animations"] = animSummaries,
            ["discovered_audio_cues"] = cueCount,
            ["evidence"] = "exact_reference",
        };
    }

    private static Dictionary<string, object?> BuildNativeStateEvidence(
        PeImage pe,
        string exePath,
        List<X64StateAnimAnalyzer.StateAnimResult> armStates,
        List<X64StateAnimAnalyzer.StateAnimResult> bodyStates,
        List<X64StateAnimAnalyzer.RemapEntry> armRemaps)
    {
        var fi = new FileInfo(exePath);
        var formatter = new IntelFormatter();

        List<string> DisasmRange(uint startRva, int maxBytes, bool stopAtRet = true)
        {
            var lines = new List<string>();
            if (!pe.TryRvaToOffset(startRva, out var off)) return lines;
            var len = Math.Min(maxBytes, pe.Data.Length - off);
            if (len <= 0) return lines;
            var reader = new ByteArrayCodeReader(pe.Data, off, len);
            var dec = Iced.Intel.Decoder.Create(64, reader, pe.ImageBase + startRva);
            var endIp = pe.ImageBase + startRva + (uint)len;
            var output = new StringOutput();
            while (dec.IP < endIp)
            {
                dec.Decode(out var instr);
                if (instr.IsInvalid) break;
                output.Reset();
                formatter.Format(instr, output);
                lines.Add($"0x{instr.IP - pe.ImageBase:x}: {output.ToStringAndReset()}");
                if (stopAtRet && instr.Mnemonic == Mnemonic.Ret) break;
            }
            return lines;
        }

        object FormatStates(List<X64StateAnimAnalyzer.StateAnimResult> list) => list.Select(s => new
        {
            state_name = s.StateName,
            class_name = s.ClassName,
            vtable_rva = $"0x{s.VtableRva:x}",
            vfuncs = s.Vfuncs.Select(f => $"0x{f:x}").ToList(),
            can_enter_rva = s.Vfuncs.Count > 1 ? $"0x{s.Vfuncs[1]:x}" : null,
            can_enter_disasm = s.Vfuncs.Count > 1 ? DisasmRange(s.Vfuncs[1], 64, stopAtRet: true) : new List<string>(),
            played_indices = s.PlayedIndices,
            checked_indices = s.CheckedIndices,
            dynamic_call_count = s.DynamicCallCount,
            followed_helpers = s.FollowedHelpers.Select(h => $"0x{h:x}").ToList(),
            evidence = "code_inference",
        }).ToList();

        return new Dictionary<string, object?>
        {
            ["game_build_fingerprint"] = new
            {
                exe_name = fi.Name,
                file_size = fi.Length,
                last_write_utc = fi.LastWriteTimeUtc.ToString("O"),
                sha256 = Sha256File(exePath),
                image_base = $"0x{pe.ImageBase:x}",
            },
            ["state_manager_architecture"] = new
            {
                evidence = "code_inference",
                primary_array_field = "[DSMultiStateManager + 0x10] (mStates[0..9], mutually exclusive priority order)",
                primary_registration_order = new[]
                {
                    "0: Sequence (0xdd805f)",
                    "1: ForceSleep (0xdd80c9)",
                    "2: UseSensor (0xdd8134)",
                    "3: KnotSpace (0xdd819f)",
                    "4: Drown (0xdd820a)",
                    "5: Pacify (0xdd8275)",
                    "6: StressMax (0xdd82e4)",
                    "7: Guard (0xdd8353)",
                    "8: SearchEnemy (0xdd83be)",
                    "9: Sleep (0xdd842e, CanEnter returns true -> fallback)",
                },
                manual_light_conflict_resolution =
                    "Sleep is written to mStates[9] ([rbx+0x10]+0x48 at RVA 0xdd8438), whereas ManualLight is written to a SEPARATE secondary state slot ([rbx+0x48] at RVA 0xdd84ac, object size 0x20 vs 0x18). Therefore Sleep::CanEnter() == true does NOT shadow ManualLight.",
                sleep_registration_disasm = DisasmRange(0xdd8428, 36, stopAtRet: false),
                manual_light_registration_disasm = DisasmRange(0xdd8498, 48, stopAtRet: false),
            },
            ["arm_states"] = FormatStates(armStates),
            ["body_states"] = FormatStates(bodyStates),
            ["arm_remaps"] = armRemaps.Select(r => new
            {
                from_index = r.FromIndex,
                to_index = r.ToIndex,
                helper_rva = $"0x{r.FuncRva:x}",
                evidence = "code_inference",
            }).ToList(),
            ["one_shot_action_notes"] = new[]
            {
                new { action = "PainLp (Arm idx 54)", call_site_rva = "0xdd6412", status = "partial_code_evidence", evidence = "code_inference" },
                new { action = "Drown 3-stage (Arm 25/26/27, Body 11/12/13)", call_site_rva = "0xdea8d0 / 0xdeab10 (dyn=3)", status = "dynamic_dispatch", evidence = "code_inference" },
                new { action = "Good / Happy A,B / Damage / Scared / Worry", call_site_rva = (string?)null, status = "unresolved", evidence = "unresolved" },
            },
        };
    }

    private static void DiscoverAudioRefsRecursive(
        DecimaGame game,
        ObjectId id,
        string chain,
        int depth,
        int maxDepth,
        HashSet<ObjectId> walked,
        List<(string Chain, ObjectId Target, string Kind)> found)
    {
        if (depth > maxDepth || !walked.Add(id)) return;
        var tname = game.ObjectType(id).Name;
        if (tname == "GraphSoundResource")
        {
            found.Add((chain, id, "GraphSoundResource"));
            return;
        }
        if (tname == "WwiseID")
        {
            found.Add((chain, id, "WwiseID"));
            return;
        }
        if (tname is "SkeletonAnimationResource" or "SkinnedModelResource" or "RegularSkinnedMeshResource"
            or "StaticMeshResource" or "Texture" or "VertexArrayResource" or "IndexArrayResource"
            or "ShaderResource" or "DataBufferResource" or "WwiseBankResource" or "WwiseWemResource")
            return;

        var obj = game.ReadObject(id, readSubgroups: false);
        var refs = new List<(string Path, ObjectId Target)>();
        CollectDirectObjectRefs(obj, "", refs);
        foreach (var (p, tgt) in refs)
        {
            var ct = game.ObjectType(tgt).Name;
            if (ct is "GraphSoundResource" or "WwiseID" or "GraphProgramResource" or "NodeConstantsResource"
                or "NodeGraphComponentResource" or "SoundComponentResource" or "SoundGroup")
            {
                DiscoverAudioRefsRecursive(game, tgt, $"{chain}.{p}", depth + 1, maxDepth, walked, found);
            }
        }
    }

    private static void CollectDirectObjectRefs(object? val, string path, List<(string Path, ObjectId Target)> results)
    {
        if (val is null) return;
        if (val is ObjectRef r) { results.Add((path, r.Id)); return; }
        if (val is TypedObject to)
        {
            foreach (var kv in to.Fields)
                CollectDirectObjectRefs(kv.Value, string.IsNullOrEmpty(path) ? kv.Key : $"{path}.{kv.Key}", results);
            return;
        }
        if (val is IReadOnlyList<object?> list)
        {
            for (var i = 0; i < list.Count; i++)
                CollectDirectObjectRefs(list[i], $"{path}[{i}]", results);
        }
    }

    private static ObjectId FindOwnerEntity(DecimaGame game, ObjectId compId)
    {
        var refs = ReferenceScanner.FindReferences(game, compId, includeParentGroups: false);
        foreach (var r in refs)
            if (r.SourceType == "EntityResource") return r.SourceId;
        throw new InvalidOperationException($"No EntityResource referencing {compId} found in group {compId.GroupId}");
    }

    private static ObjectId FindSiblingComponent(DecimaGame game, ObjectId entityId, string typeName)
    {
        var ent = game.ReadObject(entityId, readSubgroups: false);
        foreach (var item in ent.GetList("EntityComponentResources"))
            if (item is ObjectRef r && game.ObjectType(r.Id).Name == typeName)
                return r.Id;
        throw new InvalidOperationException($"Entity {entityId} has no component of type {typeName}");
    }

    private static (bool Ok, string Stderr) RunVgmstream(string vgmExe, string wemPath, string wavPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = vgmExe,
                Arguments = $"-o \"{wavPath}\" \"{wemPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(30000);
            return (p.ExitCode == 0, stderr.Trim());
        }
        catch (Exception e)
        {
            return (false, e.Message);
        }
    }

    private static string Sha256File(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }
}
