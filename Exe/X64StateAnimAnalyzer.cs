using System.Text;
using Iced.Intel;
using OdradekSharp.Ds2;

namespace OdradekSharp.Exe;

/// <summary>
/// Generic x64 static analyzer for Decima C++ state-machine classes in <c>DS2.exe</c>,
/// powered by the <c>Iced</c> x86/x64 disassembler and <see cref="PeImage"/>.
/// Extracts animation indices passed to a component's virtual <c>PlayAnimation</c> slot
/// (default <c>vtable+0x68</c>, <c>edx</c> = index) and compared against the current-animation
/// field (default <c>[component+0x9c]</c>), across both primary and <c>UNW_FLAG_CHAININFO</c>
/// chained <c>.pdata</c> chunks plus local helper callees.
/// </summary>
public static class X64StateAnimAnalyzer
{
    public sealed record StateAnimResult(
        string StateName,
        string ClassName,
        uint VtableRva,
        List<uint> Vfuncs,
        List<int> PlayedIndices,
        List<int> CheckedIndices,
        int DynamicCallCount,
        List<uint> FollowedHelpers)
    {
        public List<int> AllIndices => PlayedIndices.Concat(CheckedIndices).Distinct().OrderBy(x => x).ToList();
    }

    public sealed record RemapEntry(int FromIndex, int ToIndex, uint FuncRva);

    /// <summary>
    /// Analyzes every MSVC RTTI class matching <paramref name="statePrefix"/> that has a primary vtable.
    /// </summary>
    public static List<StateAnimResult> AnalyzeStatePrefix(
        PeImage pe,
        string statePrefix,
        int vtableSlotOffset = 0x68,
        int currentAnimOffset = 0x9C,
        int maxAnimIndex = 256,
        int maxHelperDepth = 2)
    {
        var classes = MsvcRttiScanner.FindClasses(pe, statePrefix, maxVfuncs: 10);
        var stateClasses = classes
            .Where(c => c.Vtables.Any(v => v.Offset == 0))
            .ToList();

        if (stateClasses.Count == 0)
            return [];

        var allVfuncs = stateClasses
            .SelectMany(c => c.Vtables.First(v => v.Offset == 0).Functions)
            .Where(r => r > 0x200000)
            .ToList();
        var minLocal = allVfuncs.Count > 0 ? allVfuncs.Min() - 0x10000u : 0u;
        var maxLocal = allVfuncs.Count > 0 ? allVfuncs.Max() + 0x10000u : 0u;
        var allStateVfuncSet = new HashSet<uint>(allVfuncs);

        var results = new List<StateAnimResult>();
        foreach (var cls in stateClasses)
        {
            var vt = cls.Vtables.First(v => v.Offset == 0);
            var shortName = ExtractShortStateName(cls.DisplayName, statePrefix);

            var played = new SortedSet<int>();
            var checkedSet = new SortedSet<int>();
            var helpers = new SortedSet<uint>();
            var visitedFuncs = new HashSet<uint>();
            var dynamicCalls = 0;

            for (var slot = 1; slot < vt.Functions.Count; slot++)
            {
                var vf = vt.Functions[slot];
                if (vf < 0x200000) continue;
                ScanFunctionRecursive(
                    pe, vf, depth: 0, maxHelperDepth, minLocal, maxLocal,
                    allStateVfuncSet, vtableSlotOffset, currentAnimOffset, maxAnimIndex,
                    visitedFuncs, played, checkedSet, helpers, ref dynamicCalls);
            }

            results.Add(new StateAnimResult(
                shortName, cls.DisplayName, vt.VtableRva, vt.Functions,
                played.ToList(), checkedSet.ToList(), dynamicCalls, helpers.ToList()));
        }

        return results.OrderBy(r => r.StateName, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Decodes a remapping helper function with <c>Iced</c> to extract inline stack-initialized
    /// <c>(fromIdx, toIdx)</c> pairs written via <c>mov dword ptr [rbp+disp], imm32</c>.
    /// </summary>
    public static List<RemapEntry> ExtractStackRemapPairs(PeImage pe, uint funcRva, int maxAnimIndex = 256)
    {
        var entries = new List<RemapEntry>();
        var writes = new List<(long Disp, int Val)>();
        var regImm = new Dictionary<Register, int>();

        foreach (var ch in pe.GetFunctionChunks(funcRva))
        {
            foreach (var instr in DecodeChunk(pe, ch))
            {
                if (instr.Mnemonic == Mnemonic.Mov &&
                    instr.Op0Kind == OpKind.Register &&
                    IsImmediate(instr.Op1Kind))
                {
                    var val = unchecked((int)instr.GetImmediate(1));
                    if (val >= 0 && val < maxAnimIndex)
                        regImm[instr.Op0Register] = val;
                    else
                        regImm.Remove(instr.Op0Register);
                }
                else if (instr.Mnemonic == Mnemonic.Xor &&
                         instr.Op0Kind == OpKind.Register &&
                         instr.Op1Kind == OpKind.Register &&
                         instr.Op0Register == instr.Op1Register)
                {
                    regImm[instr.Op0Register] = 0;
                }
                else if (instr.Mnemonic == Mnemonic.Mov &&
                         instr.Op0Kind == OpKind.Memory &&
                         instr.MemoryBase == Register.RBP &&
                         instr.MemoryIndex == Register.None &&
                         instr.MemorySize == MemorySize.UInt32)
                {
                    var disp = unchecked((long)instr.MemoryDisplacement64);
                    int? val = null;
                    if (IsImmediate(instr.Op1Kind))
                        val = unchecked((int)instr.GetImmediate(1));
                    else if (instr.Op1Kind == OpKind.Register && regImm.TryGetValue(instr.Op1Register, out var rv))
                        val = rv;

                    if (val is >= 0 && val.Value < maxAnimIndex)
                        writes.Add((disp, val.Value));
                }
            }
        }

        var byDisp = new Dictionary<long, int>();
        foreach (var (d, v) in writes)
            byDisp[d] = v;

        var used = new HashSet<long>();
        foreach (var (d, v) in writes)
        {
            if (used.Contains(d)) continue;
            if (byDisp.TryGetValue(d + 4, out var toVal))
            {
                entries.Add(new RemapEntry(v, toVal, funcRva));
                used.Add(d);
                used.Add(d + 4);
            }
        }
        return entries;
    }

    /// <summary>Finds direct <c>call</c>/<c>jmp</c> callees of <paramref name="funcRva"/> inside <c>.text</c>.</summary>
    public static List<uint> FindDirectCallees(PeImage pe, uint funcRva)
    {
        var callees = new SortedSet<uint>();
        foreach (var ch in pe.GetFunctionChunks(funcRva))
        {
            foreach (var instr in DecodeChunk(pe, ch))
            {
                if (instr.Mnemonic is Mnemonic.Call or Mnemonic.Jmp &&
                    instr.Op0Kind is OpKind.NearBranch64 or OpKind.NearBranch32)
                {
                    var tgt = unchecked((uint)(instr.NearBranchTarget - pe.ImageBase));
                    if (pe.IsTextRva(tgt) && pe.TryFindRuntimeFunction(tgt, out var rf) && rf.BeginRva == tgt)
                        callees.Add(tgt);
                }
            }
        }
        return callees.ToList();
    }

    private static void ScanFunctionRecursive(
        PeImage pe,
        uint funcRva,
        int depth,
        int maxHelperDepth,
        uint minLocal,
        uint maxLocal,
        HashSet<uint> stateVfuncs,
        int vslot,
        int curOffset,
        int maxAnimIndex,
        HashSet<uint> visited,
        SortedSet<int> played,
        SortedSet<int> checkedSet,
        SortedSet<uint> helpers,
        ref int dynamicCalls)
    {
        if (!visited.Add(funcRva)) return;
        var localCallees = new List<uint>();

        foreach (var ch in pe.GetFunctionChunks(funcRva))
        {
            var edxCandidates = new HashSet<int>();
            var regImm = new Dictionary<Register, int>();
            var vslotRegs = new HashSet<Register>();
            var sawCondJumpSinceCall = false;

            foreach (var instr in DecodeChunk(pe, ch))
            {
                // Track `mov rX, [rY + vslot]` (MSVC hoists vtable slot load before conditional edx load + `call rX`)
                if (instr.Mnemonic == Mnemonic.Mov &&
                    instr.Op0Kind == OpKind.Register &&
                    instr.Op1Kind == OpKind.Memory &&
                    instr.MemoryBase != Register.None &&
                    instr.MemoryIndex == Register.None &&
                    unchecked((long)instr.MemoryDisplacement64) == vslot)
                {
                    vslotRegs.Add(instr.Op0Register);
                    continue;
                }

                // Track conditional jumps so `mov edx, A; jcc +5; mov edx, B; call r9` captures BOTH A and B
                if (instr.FlowControl == FlowControl.ConditionalBranch)
                {
                    sawCondJumpSinceCall = true;
                    continue;
                }

                // Track immediate loads into any 32/64-bit GP register (for `cmov* edx, rX` and `mov edx, imm`)
                if (instr.Mnemonic == Mnemonic.Mov &&
                    instr.Op0Kind == OpKind.Register &&
                    IsImmediate(instr.Op1Kind))
                {
                    var v = instr.GetImmediate(1);
                    var reg = instr.Op0Register;
                    vslotRegs.Remove(reg);
                    if (v < (ulong)maxAnimIndex)
                    {
                        regImm[reg] = (int)v;
                        if (reg is Register.EDX or Register.RDX)
                        {
                            if (!sawCondJumpSinceCall) edxCandidates.Clear();
                            edxCandidates.Add((int)v);
                        }
                    }
                    else
                    {
                        regImm.Remove(reg);
                        if (reg is Register.EDX or Register.RDX && !sawCondJumpSinceCall)
                            edxCandidates.Clear();
                    }
                }
                else if (instr.Mnemonic == Mnemonic.Xor &&
                         instr.Op0Kind == OpKind.Register &&
                         instr.Op1Kind == OpKind.Register &&
                         instr.Op0Register == instr.Op1Register)
                {
                    var reg = instr.Op0Register;
                    vslotRegs.Remove(reg);
                    regImm[reg] = 0;
                    if (reg is Register.EDX or Register.RDX)
                    {
                        if (!sawCondJumpSinceCall) edxCandidates.Clear();
                        edxCandidates.Add(0);
                    }
                }
                else if (IsCmov(instr.Mnemonic) &&
                         instr.Op0Kind == OpKind.Register &&
                         instr.Op0Register is Register.EDX or Register.RDX &&
                         instr.Op1Kind == OpKind.Register)
                {
                    if (regImm.TryGetValue(instr.Op1Register, out var rv))
                        edxCandidates.Add(rv);
                }
                else if (instr.Mnemonic == Mnemonic.Mov &&
                         instr.Op0Kind == OpKind.Register &&
                         instr.Op0Register is Register.EDX or Register.RDX &&
                         instr.Op1Kind == OpKind.Register)
                {
                    if (regImm.TryGetValue(instr.Op1Register, out var rv))
                    {
                        if (!sawCondJumpSinceCall) edxCandidates.Clear();
                        edxCandidates.Add(rv);
                    }
                    else if (!sawCondJumpSinceCall)
                    {
                        edxCandidates.Clear();
                    }
                }
                else if (instr.Mnemonic is Mnemonic.Call or Mnemonic.Jmp)
                {
                    var isDirectVslotMem =
                        instr.Op0Kind == OpKind.Memory &&
                        instr.MemoryBase != Register.None &&
                        instr.MemoryIndex == Register.None &&
                        unchecked((long)instr.MemoryDisplacement64) == vslot;
                    var isHoistedVslotReg =
                        instr.Op0Kind == OpKind.Register &&
                        vslotRegs.Contains(instr.Op0Register);

                    if (isDirectVslotMem || isHoistedVslotReg)
                    {
                        if (edxCandidates.Count > 0)
                        {
                            foreach (var c in edxCandidates) played.Add(c);
                        }
                        else
                        {
                            dynamicCalls++;
                        }
                    }
                    else if (depth < maxHelperDepth &&
                             instr.Op0Kind is OpKind.NearBranch64 or OpKind.NearBranch32)
                    {
                        var tgt = unchecked((uint)(instr.NearBranchTarget - pe.ImageBase));
                        if (tgt >= minLocal && tgt <= maxLocal && !stateVfuncs.Contains(tgt) &&
                            pe.TryFindRuntimeFunction(tgt, out var rf) && rf.BeginRva == tgt)
                        {
                            localCallees.Add(tgt);
                        }
                    }

                    if (instr.Mnemonic == Mnemonic.Call)
                    {
                        edxCandidates.Clear();
                        regImm.Clear();
                        vslotRegs.Clear();
                        sawCondJumpSinceCall = false;
                    }
                }
                else if (instr.Mnemonic == Mnemonic.Cmp &&
                         instr.Op0Kind == OpKind.Memory &&
                         instr.MemoryBase != Register.None &&
                         instr.MemoryIndex == Register.None &&
                         unchecked((long)instr.MemoryDisplacement64) == curOffset &&
                         IsImmediate(instr.Op1Kind))
                {
                    var v = instr.GetImmediate(1);
                    if (v < (ulong)maxAnimIndex)
                        checkedSet.Add((int)v);
                }
                else if (instr.Mnemonic == Mnemonic.Ret)
                {
                    edxCandidates.Clear();
                    regImm.Clear();
                    vslotRegs.Clear();
                    sawCondJumpSinceCall = false;
                }
                else if (instr.OpCount > 0 && instr.Op0Kind == OpKind.Register)
                {
                    var reg = instr.Op0Register;
                    vslotRegs.Remove(reg);
                    regImm.Remove(reg);
                    if (reg is Register.EDX or Register.RDX or Register.DX or Register.DL && !sawCondJumpSinceCall)
                        edxCandidates.Clear();
                }
            }
        }

        foreach (var callee in localCallees)
        {
            helpers.Add(callee);
            ScanFunctionRecursive(
                pe, callee, depth + 1, maxHelperDepth, minLocal, maxLocal,
                stateVfuncs, vslot, curOffset, maxAnimIndex,
                visited, played, checkedSet, helpers, ref dynamicCalls);
        }
    }

    private static List<Instruction> DecodeChunk(PeImage pe, PeImage.RuntimeFunction chunk)
    {
        var len = (int)(chunk.EndRva - chunk.BeginRva);
        if (len <= 0 || !pe.TryRvaToOffset(chunk.BeginRva, out var off) || off + len > pe.Data.Length)
            return [];

        var reader = new ByteArrayCodeReader(pe.Data, off, len);
        var decoder = Iced.Intel.Decoder.Create(64, reader, pe.ImageBase + chunk.BeginRva);
        var endIp = pe.ImageBase + chunk.EndRva;
        var list = new List<Instruction>(len / 4);
        while (decoder.IP < endIp)
        {
            decoder.Decode(out var instr);
            if (instr.IsInvalid) continue;
            list.Add(instr);
        }
        return list;
    }

    private static bool IsImmediate(OpKind kind) => kind is
        OpKind.Immediate8 or OpKind.Immediate8_2nd or OpKind.Immediate16 or
        OpKind.Immediate32 or OpKind.Immediate64 or OpKind.Immediate8to16 or
        OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32to64;

    private static bool IsCmov(Mnemonic m) => m is
        Mnemonic.Cmova or Mnemonic.Cmovae or Mnemonic.Cmovb or Mnemonic.Cmovbe or
        Mnemonic.Cmove or Mnemonic.Cmovg or Mnemonic.Cmovge or Mnemonic.Cmovl or
        Mnemonic.Cmovle or Mnemonic.Cmovne or Mnemonic.Cmovno or Mnemonic.Cmovnp or
        Mnemonic.Cmovns or Mnemonic.Cmovo or Mnemonic.Cmovp or Mnemonic.Cmovs;

    private static string ExtractShortStateName(string displayName, string prefix)
    {
        var idx = displayName.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var rest = displayName[(idx + prefix.Length)..];
            if (!string.IsNullOrEmpty(rest)) return rest;
        }
        return displayName;
    }

    /// <summary>
    /// Formats a combined Markdown report for parallel Arm/Body state machines + animation resources.
    /// </summary>
    public static string FormatOdradekMarkdownReport(
        AnimationInspector.SimpleAnimComponentInfo armComps,
        AnimationInspector.SimpleAnimComponentInfo bodyComps,
        List<StateAnimResult> armStates,
        List<StateAnimResult> bodyStates,
        List<RemapEntry> armRemaps)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Odradek Animation Index & State Mapping");
        sb.AppendLine();
        sb.AppendLine($"- **Arm `DSSimpleAnimationComponentResource`**: `{armComps.ComponentId}` ({armComps.Animations.Count} animations)");
        sb.AppendLine($"- **Body `DSSimpleAnimationComponentResource`**: `{bodyComps.ComponentId}` ({bodyComps.Animations.Count} animations)");
        sb.AppendLine();

        sb.AppendLine("## 1. State Machine Comparison (Arm vs Body)");
        sb.AppendLine();
        sb.AppendLine("| State | Arm Play Indices | Arm Check `[+0x9c]` | Body Play Indices | Body Check `[+0x9c]` |");
        sb.AppendLine("| --- | --- | --- | --- | --- |");
        var allStateNames = armStates.Select(s => s.StateName)
            .Union(bodyStates.Select(s => s.StateName))
            .OrderBy(x => x, StringComparer.Ordinal);
        var armByState = armStates.ToDictionary(s => s.StateName);
        var bodyByState = bodyStates.ToDictionary(s => s.StateName);

        foreach (var sname in allStateNames)
        {
            armByState.TryGetValue(sname, out var a);
            bodyByState.TryGetValue(sname, out var b);
            var aPlay = a is not null && a.PlayedIndices.Count > 0 ? string.Join(", ", a.PlayedIndices) : "-";
            var aChk = a is not null && a.CheckedIndices.Count > 0 ? string.Join(", ", a.CheckedIndices) : "-";
            var bPlay = b is not null && b.PlayedIndices.Count > 0 ? string.Join(", ", b.PlayedIndices) : "-";
            var bChk = b is not null && b.CheckedIndices.Count > 0 ? string.Join(", ", b.CheckedIndices) : "-";
            sb.AppendLine($"| `{sname}` | {aPlay} | {aChk} | {bPlay} | {bChk} |");
        }
        sb.AppendLine();

        if (armRemaps.Count > 0)
        {
            sb.AppendLine("## 2. Arm Index Remapping Pairs (`DSOdradekArmComponent::PlayAnimation`)");
            sb.AppendLine();
            sb.AppendLine("| Base Arm Index | Remapped Variant Index | Helper RVA |");
            sb.AppendLine("| --- | --- | --- |");
            foreach (var r in armRemaps)
                sb.AppendLine($"| {r.FromIndex} | {r.ToIndex} | `0x{r.FuncRva:x}` |");
            sb.AppendLine();
        }

        var armIdxStates = new Dictionary<int, List<string>>();
        foreach (var s in armStates)
            foreach (var idx in s.AllIndices)
            {
                if (!armIdxStates.TryGetValue(idx, out var l)) armIdxStates[idx] = l = [];
                l.Add(s.StateName);
            }
        var bodyIdxStates = new Dictionary<int, List<string>>();
        foreach (var s in bodyStates)
            foreach (var idx in s.AllIndices)
            {
                if (!bodyIdxStates.TryGetValue(idx, out var l)) bodyIdxStates[idx] = l = [];
                l.Add(s.StateName);
            }

        sb.AppendLine("## 3. Arm Animations (`0..N-1`)");
        sb.AppendLine();
        sb.AppendLine("| Index | ObjectId | Frames | Duration (s) | States (`DS2.exe`) | Events / Sounds |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var a in armComps.Animations)
        {
            var idx = a.Index ?? -1;
            var st = armIdxStates.TryGetValue(idx, out var sl) ? string.Join(", ", sl) : "-";
            var lbl = string.IsNullOrEmpty(a.SummaryLabel) ? "-" : a.SummaryLabel;
            sb.AppendLine($"| {idx} | `{a.Id}` | {a.ApproxFrames} | {a.ComputedDuration:F3} | {st} | {lbl} |");
        }
        sb.AppendLine();

        sb.AppendLine("## 4. Body Animations (`0..N-1`)");
        sb.AppendLine();
        sb.AppendLine("| Index | ObjectId | Frames | Duration (s) | States (`DS2.exe`) | Events / Sounds |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var b in bodyComps.Animations)
        {
            var idx = b.Index ?? -1;
            var st = bodyIdxStates.TryGetValue(idx, out var sl) ? string.Join(", ", sl) : "-";
            var lbl = string.IsNullOrEmpty(b.SummaryLabel) ? "-" : b.SummaryLabel;
            sb.AppendLine($"| {idx} | `{b.Id}` | {b.ApproxFrames} | {b.ComputedDuration:F3} | {st} | {lbl} |");
        }

        return sb.ToString();
    }
}
