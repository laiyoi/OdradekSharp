using System.Buffers.Binary;
using System.Text;
using OdradekSharp.Ds2;
using OdradekSharp.Rtti;

namespace OdradekSharp.Export;

/// <summary>
/// Parses Wwise SoundBanks (version 150 / DS2): BKHD, DIDX/DATA embedded WEMs,
/// and HIRC Event -> Action -> Container/Sound -> WEM Media ID chains.
/// </summary>
public sealed class WwiseBankParser
{
    public sealed record EmbeddedWem(uint MediaId, ObjectId BankObjectId, uint BankId, int DataOffset, int Size);

    public sealed record HircEvent(uint Id, uint BankId, ObjectId BankObjectId, List<uint> ActionIds);

    public sealed record HircAction(uint Id, uint BankId, ushort ActionType, uint ReferenceId);

    public sealed record HircSound(
        uint Id,
        uint BankId,
        uint PluginId,
        byte StreamType,
        uint SourceId,
        uint InMemoryMediaSize,
        uint DirectParentId,
        Dictionary<string, float> InitialParams);

    public sealed record HircContainer(
        uint Id,
        byte HircType,
        string TypeName,
        uint BankId,
        uint DirectParentId,
        Dictionary<string, float> InitialParams);

    public sealed record ResolvedWemLeaf(
        uint SourceId,
        string StreamType,
        uint SoundHircId,
        uint BankId,
        ObjectId BankObjectId,
        List<string> HircChain,
        Dictionary<string, float> SoundParams,
        Dictionary<string, float> ContainerParams);

    public Dictionary<uint, List<HircEvent>> EventsById { get; } = [];
    public Dictionary<uint, HircAction> ActionsById { get; } = [];
    public Dictionary<uint, HircSound> SoundsById { get; } = [];
    public Dictionary<uint, HircContainer> ContainersById { get; } = [];
    public Dictionary<uint, List<uint>> ChildrenByParentId { get; } = [];
    public Dictionary<uint, EmbeddedWem> EmbeddedWemsByMediaId { get; } = [];
    public Dictionary<uint, byte[]> BankDataByBankId { get; } = [];
    public Dictionary<uint, ObjectId> BankObjIdByBankId { get; } = [];
    public Dictionary<uint, ObjectId> ExternalWemObjByMediaId { get; } = [];

    /// <summary>Loads all <c>WwiseBankResource</c> objects in the game and indexes their HIRC + DIDX/DATA.</summary>
    public static WwiseBankParser LoadAllBanks(DecimaGame game, Action<string>? log = null)
    {
        var parser = new WwiseBankParser();
        var bankRefs = game.FindObjects("WwiseBankResource", includeDerived: false).ToList();
        log?.Invoke($"Indexing {bankRefs.Count} WwiseBankResource objects...");

        foreach (var (bankObjId, _) in bankRefs)
        {
            var bankObj = game.ReadObject(bankObjId, readSubgroups: false);
            if (bankObj["BankData"] is not byte[] data || data.Length < 16)
                continue;

            // Index external WEM references listed on the bank
            if (bankObj["WemIDs"] is int[] wemIds && bankObj["Wems"] is IReadOnlyList<object?> wemList)
            {
                var count = Math.Min(wemIds.Length, wemList.Count);
                for (var i = 0; i < count; i++)
                {
                    if (wemList[i] is ObjectRef wr)
                        parser.ExternalWemObjByMediaId[unchecked((uint)wemIds[i])] = wr.Id;
                }
            }

            parser.ParseBank(bankObjId, data);
        }

        log?.Invoke($"Indexed {parser.BankDataByBankId.Count} banks: " +
                    $"{parser.EventsById.Count} events, {parser.ActionsById.Count} actions, " +
                    $"{parser.SoundsById.Count} sounds, {parser.ContainersById.Count} containers, " +
                    $"{parser.EmbeddedWemsByMediaId.Count} embedded WEMs, {parser.ExternalWemObjByMediaId.Count} bank-linked external WEMs.");
        return parser;
    }

    /// <summary>Also scans all <c>WwiseWemResource</c> objects in the specified groups (or all groups) for loose streamed WEMs.</summary>
    public void IndexLooseWemsForIds(DecimaGame game, HashSet<uint> neededMediaIds, Action<string>? log = null)
    {
        var missing = neededMediaIds.Where(id => !EmbeddedWemsByMediaId.ContainsKey(id) && !ExternalWemObjByMediaId.ContainsKey(id)).ToHashSet();
        if (missing.Count == 0) return;

        log?.Invoke($"Searching WwiseWemResource objects for {missing.Count} non-embedded WEM ID(s)...");
        var wemObjs = game.FindObjects("WwiseWemResource", includeDerived: true).ToList();
        // Group by groupId so each group is only read once
        foreach (var grp in wemObjs.GroupBy(x => x.Id.GroupId))
        {
            if (missing.Count == 0) break;
            var objects = game.ReadGroup(grp.Key, readSubgroups: false);
            foreach (var (id, _) in grp)
            {
                if (id.ObjectIndex >= objects.Count) continue;
                var obj = objects[id.ObjectIndex];
                if (obj["WemID"] is int wid)
                {
                    var uwid = unchecked((uint)wid);
                    if (missing.Contains(uwid))
                    {
                        ExternalWemObjByMediaId[uwid] = id;
                        missing.Remove(uwid);
                    }
                }
            }
        }
        log?.Invoke($"Loose WEM scan complete; remaining unresolved WEM IDs: {missing.Count}");
    }

    /// <summary>Resolves a Wwise Event ID (from <c>WwiseID.Id</c>) through HIRC to all reachable leaf WEMs.</summary>
    public List<ResolvedWemLeaf> ResolveEvent(uint eventId)
    {
        var leaves = new List<ResolvedWemLeaf>();
        if (!EventsById.TryGetValue(eventId, out var events))
            return leaves;

        var visitedHirc = new HashSet<uint>();
        foreach (var ev in events)
        {
            var chainBase = $"Event({ev.Id})";
            foreach (var actId in ev.ActionIds)
            {
                if (!ActionsById.TryGetValue(actId, out var act))
                    continue;
                // ActionType high byte 0x04 = Play (0x0403 / 0x0404); follow Play actions primarily
                var actMajor = act.ActionType >> 8;
                if (actMajor != 0x04 && act.ActionType != 0x04)
                    continue;
                var chain = new List<string> { chainBase, $"Action({act.Id},type=0x{act.ActionType:x4})" };
                WalkHircNode(act.ReferenceId, ev.BankId, ev.BankObjectId, chain, new Dictionary<string, float>(), visitedHirc, leaves);
            }
        }
        return leaves;
    }

    /// <summary>Extracts raw <c>.wem</c> bytes for a <paramref name="mediaId"/> from embedded DIDX/DATA or external <c>WwiseWemResource</c>.</summary>
    public bool TryExtractWemBytes(DecimaGame game, uint mediaId, out byte[] bytes, out string sourceDesc)
    {
        if (EmbeddedWemsByMediaId.TryGetValue(mediaId, out var emb) &&
            BankDataByBankId.TryGetValue(emb.BankId, out var bankData) &&
            emb.DataOffset >= 0 && emb.DataOffset + emb.Size <= bankData.Length)
        {
            bytes = bankData.AsSpan(emb.DataOffset, emb.Size).ToArray();
            sourceDesc = $"embedded:{emb.BankObjectId}(bank={emb.BankId},off={emb.DataOffset},len={emb.Size})";
            return true;
        }

        if (ExternalWemObjByMediaId.TryGetValue(mediaId, out var wemObjId))
        {
            var obj = game.ReadObject(wemObjId, readSubgroups: false);
            if (obj["WemData"] is byte[] inline && inline.Length > 0)
            {
                bytes = inline;
                sourceDesc = $"inline:{wemObjId}(len={inline.Length})";
                return true;
            }
            if (obj["StreamingDataSource"] is TypedObject sds)
            {
                var loc = sds.Get<string>("Location");
                var off = sds["Offset"] is long l ? l : (sds["Offset"] is int ii ? ii : 0L);
                var len = sds["Length"] is int li ? li : (sds["Length"] is long ll ? (int)ll : 0);
                if (!string.IsNullOrEmpty(loc) && len > 0)
                {
                    var resolved = StreamingGraph.ResolveGamePath(game.Root, loc);
                    if (File.Exists(resolved))
                    {
                        using var df = Io.DataFile.Open(resolved);
                        bytes = df.Read(off, len);
                        sourceDesc = $"stream:{wemObjId}({loc}@{off}+{len})";
                        return true;
                    }
                }
            }
        }

        bytes = [];
        sourceDesc = "";
        return false;
    }

    private void WalkHircNode(
        uint nodeId,
        uint bankId,
        ObjectId bankObjId,
        List<string> chain,
        Dictionary<string, float> inheritedContainerParams,
        HashSet<uint> visited,
        List<ResolvedWemLeaf> leaves)
    {
        if (nodeId == 0 || !visited.Add(nodeId)) return;

        if (SoundsById.TryGetValue(nodeId, out var snd))
        {
            var streamName = snd.StreamType switch
            {
                0 => "Embedded",
                1 => "Prefetch",
                2 => "Streamed",
                _ => $"Unknown({snd.StreamType})",
            };
            var fullChain = new List<string>(chain) { $"Sound({snd.Id},src={snd.SourceId},{streamName})" };
            leaves.Add(new ResolvedWemLeaf(
                snd.SourceId, streamName, snd.Id, snd.BankId,
                BankObjIdByBankId.GetValueOrDefault(snd.BankId, bankObjId),
                fullChain, snd.InitialParams, new Dictionary<string, float>(inheritedContainerParams)));
            return;
        }

        if (ContainersById.TryGetValue(nodeId, out var cntr))
        {
            var nextChain = new List<string>(chain) { $"{cntr.TypeName}({cntr.Id})" };
            var merged = new Dictionary<string, float>(inheritedContainerParams);
            foreach (var kv in cntr.InitialParams) merged[kv.Key] = kv.Value;

            if (ChildrenByParentId.TryGetValue(nodeId, out var kids))
            {
                foreach (var kid in kids)
                    WalkHircNode(kid, bankId, bankObjId, nextChain, merged, visited, leaves);
            }
        }
    }

    private void ParseBank(ObjectId bankObjId, byte[] data)
    {
        uint bankId = 0;
        var didxEntries = new List<(uint MediaId, int Offset, int Size)>();
        var dataChunkStart = -1;
        var pos = 0;

        while (pos + 8 <= data.Length)
        {
            var tag = Encoding.ASCII.GetString(data, pos, 4);
            var sz = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos + 4, 4));
            if (sz < 0 || pos + 8 + sz > data.Length) break;
            var bodyOff = pos + 8;

            if (tag == "BKHD" && sz >= 8)
            {
                bankId = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(bodyOff + 4, 4));
                BankDataByBankId[bankId] = data;
                BankObjIdByBankId[bankId] = bankObjId;
            }
            else if (tag == "DIDX")
            {
                for (var i = 0; i + 12 <= sz; i += 12)
                {
                    var mid = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(bodyOff + i, 4));
                    var off = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(bodyOff + i + 4, 4));
                    var len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(bodyOff + i + 8, 4));
                    didxEntries.Add((mid, off, len));
                }
            }
            else if (tag == "DATA")
            {
                dataChunkStart = bodyOff;
            }
            else if (tag == "HIRC" && sz >= 4)
            {
                ParseHirc(bankId, bankObjId, data.AsSpan(bodyOff, sz));
            }

            pos += 8 + sz;
        }

        if (dataChunkStart >= 0)
        {
            foreach (var (mid, off, len) in didxEntries)
            {
                EmbeddedWemsByMediaId.TryAdd(mid, new EmbeddedWem(mid, bankObjId, bankId, dataChunkStart + off, len));
            }
        }
    }

    private void ParseHirc(uint bankId, ObjectId bankObjId, ReadOnlySpan<byte> hirc)
    {
        var count = BinaryPrimitives.ReadUInt32LittleEndian(hirc.Slice(0, 4));
        var p = 4;
        for (uint i = 0; i < count && p + 9 <= hirc.Length; i++)
        {
            var htype = hirc[p];
            var hsz = BinaryPrimitives.ReadInt32LittleEndian(hirc.Slice(p + 1, 4));
            if (hsz < 4 || p + 5 + hsz > hirc.Length) break;
            var hid = BinaryPrimitives.ReadUInt32LittleEndian(hirc.Slice(p + 5, 4));
            var body = hirc.Slice(p + 9, hsz - 4);
            p += 5 + hsz;

            switch (htype)
            {
                case 4: // Event
                    ParseEvent(hid, bankId, bankObjId, body);
                    break;
                case 3: // Action
                    ParseAction(hid, bankId, body);
                    break;
                case 2: // Sound
                    ParseSound(hid, bankId, body);
                    break;
                case 5: // RanSeqCntr
                case 6: // SwitchCntr
                case 7: // ActorMixer
                case 9: // LayerCntr
                    ParseContainer(hid, htype, bankId, body);
                    break;
            }
        }
    }

    private void ParseEvent(uint hid, uint bankId, ObjectId bankObjId, ReadOnlySpan<byte> body)
    {
        if (body.Length < 1) return;
        var pos = 0;
        var n = ReadVarint(body, ref pos);
        var actions = new List<uint>();
        for (var i = 0; i < n && pos + 4 <= body.Length; i++)
        {
            actions.Add(BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(pos, 4)));
            pos += 4;
        }
        if (!EventsById.TryGetValue(hid, out var list))
            EventsById[hid] = list = [];
        list.Add(new HircEvent(hid, bankId, bankObjId, actions));
    }

    private void ParseAction(uint hid, uint bankId, ReadOnlySpan<byte> body)
    {
        if (body.Length < 6) return;
        var actionType = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(0, 2));
        var refId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(2, 4));
        ActionsById.TryAdd(hid, new HircAction(hid, bankId, actionType, refId));
    }

    private void ParseSound(uint hid, uint bankId, ReadOnlySpan<byte> body)
    {
        // Wwise v150 BankSourceData: pluginID(4), streamType(1), sourceID(4), inMemoryMediaSize(4), sourceBits(1)
        if (body.Length < 14) return;
        var pluginId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(0, 4));
        var streamType = body[4];
        var sourceId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(5, 4));
        var memSize = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(9, 4));
        // NodeBaseParams starts at offset 14 (for standard non-plugin-param codecs)
        var (parentId, initialParams) = ParseNodeBaseParamsV150(body.Slice(14));
        SoundsById.TryAdd(hid, new HircSound(hid, bankId, pluginId, streamType, sourceId, memSize, parentId, initialParams));
        if (parentId != 0)
            AddChild(parentId, hid);
    }

    private void ParseContainer(uint hid, byte htype, uint bankId, ReadOnlySpan<byte> body)
    {
        var typeName = htype switch
        {
            5 => "RanSeqCntr",
            6 => "SwitchCntr",
            7 => "ActorMixer",
            9 => "LayerCntr",
            _ => $"Hirc{htype}",
        };
        var (parentId, initialParams) = ParseNodeBaseParamsV150(body);
        ContainersById.TryAdd(hid, new HircContainer(hid, htype, typeName, bankId, parentId, initialParams));
        if (parentId != 0)
            AddChild(parentId, hid);
    }

    private void AddChild(uint parentId, uint childId)
    {
        if (!ChildrenByParentId.TryGetValue(parentId, out var list))
            ChildrenByParentId[parentId] = list = [];
        if (!list.Contains(childId))
            list.Add(childId);
    }

    /// <summary>
    /// Reads <c>DirectParentID</c> and <c>NodeInitialParams</c> (Volume/Pitch/LPF/HPF/Loop) from Wwise v150 <c>NodeBaseParams</c>.
    /// </summary>
    private static (uint DirectParentId, Dictionary<string, float> Params) ParseNodeBaseParamsV150(ReadOnlySpan<byte> s)
    {
        var props = new Dictionary<string, float>();
        try
        {
            var p = 0;
            // 1. NodeInitialFxParams: bIsOverrideParentFX(1), uNumFx(1)
            if (p + 2 > s.Length) return (0, props);
            p++; // bIsOverrideParentFX
            var numFx = s[p++];
            if (numFx > 0)
            {
                if (p + 1 > s.Length) return (0, props);
                p++; // bitsFXBypass
                p += numFx * 6; // uFXIndex(1) + fxID(4) + bIsShareSet(1) (v150: 1+4+1 = 6 bytes per FX; v145+ has bitflags)
            }

            // 2. NodeInitialFxParams metadata (v150: bIsOverrideParentMetadata(1), uNumFx(1))
            if (p + 2 > s.Length) return (0, props);
            p++; // overrideParentMetadata
            var numMeta = s[p++];
            p += numMeta * 6;

            // 3. Wwise v150: OverrideBusId(4), DirectParentID(4) (no bOverrideAttachmentParams byte)
            if (p + 8 > s.Length) return (0, props);
            p += 4; // OverrideBusId
            var directParentId = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(p, 4));
            p += 4;

            // 4. byBitVector(1) + NodeInitialParams (propBundle: count(1), ids[count], values[count*4])
            if (p + 2 <= s.Length)
            {
                p++; // byBitVector
                var propCount = s[p++];
                if (propCount <= 32 && p + propCount * 5 <= s.Length)
                {
                    var ids = s.Slice(p, propCount);
                    var vals = s.Slice(p + propCount, propCount * 4);
                    for (var i = 0; i < propCount; i++)
                    {
                        var pname = WwisePropName(ids[i]);
                        var fval = BinaryPrimitives.ReadSingleLittleEndian(vals.Slice(i * 4, 4));
                        props[pname] = fval;
                    }
                }
            }

            return (directParentId, props);
        }
        catch
        {
            return (0, props);
        }
    }

    private static string WwisePropName(byte id) => id switch
    {
        0 => "Volume",
        1 => "LFE",
        2 => "Pitch",
        3 => "LPF",
        4 => "HPF",
        5 => "BusVolume",
        6 => "MakeUpGain",
        7 => "Priority",
        11 => "InitialDelay",
        12 => "Loop",
        13 => "InitialDelaySec",
        _ => $"Prop_{id}",
    };

    private static int ReadVarint(ReadOnlySpan<byte> s, ref int pos)
    {
        var result = 0;
        while (pos < s.Length)
        {
            var b = s[pos++];
            result = (result << 7) | (b & 0x7F);
            if ((b & 0x80) == 0) break;
        }
        return result;
    }
}
