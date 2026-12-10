using System.Buffers.Binary;
using System.Text;

namespace OdradekSharp.Exe;

/// <summary>
/// Generic x64 MSVC RTTI scanner: locates <c>TypeDescriptor</c> strings (<c>.?AV...@@</c>),
/// resolves their <c>RTTICompleteObjectLocator</c> entries in <c>.rdata</c>, and recovers
/// class vtables and virtual function RVAs.
/// </summary>
public static class MsvcRttiScanner
{
    public sealed record VtableInfo(uint VtableRva, uint Offset, List<uint> Functions);

    public sealed record ClassRttiInfo(string DecoratedName, string DisplayName, List<VtableInfo> Vtables);

    /// <summary>
    /// Finds all C++ classes whose decorated MSVC RTTI name contains <paramref name="substring"/>
    /// (case-insensitive) and resolves their vtables in <c>.rdata</c>.
    /// </summary>
    public static List<ClassRttiInfo> FindClasses(PeImage pe, string substring, int maxVfuncs = 24)
    {
        var results = new List<ClassRttiInfo>();
        var data = pe.Data;
        var rdata = pe.RdataSection;
        var rdataSpan = data.AsSpan(rdata.PointerToRawData, rdata.SizeOfRawData);

        // Scan for ".?AV" (class) and ".?AU" (struct) TypeDescriptor name prefixes
        ReadOnlySpan<byte> classPrefix = ".?AV"u8;
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var pos = 0;
        while (pos < data.Length - 4)
        {
            var idx = data.AsSpan(pos).IndexOf(classPrefix);
            if (idx < 0) break;
            var absOff = pos + idx;
            pos = absOff + 4;

            var nullIdx = Array.IndexOf(data, (byte)0, absOff, Math.Min(256, data.Length - absOff));
            if (nullIdx < 0) continue;
            var decorated = Encoding.ASCII.GetString(data, absOff, nullIdx - absOff);
            if (!decorated.EndsWith("@@", StringComparison.Ordinal)) continue;
            if (!decorated.Contains(substring, StringComparison.OrdinalIgnoreCase)) continue;
            if (!seenNames.Add(decorated)) continue;

            // TypeDescriptor starts 0x10 bytes before the name string
            var tdOff = absOff - 0x10;
            if (!pe.TryOffsetToRva(tdOff, out var tdRva)) continue;

            var vtables = FindVtablesForTypeDescriptor(pe, rdataSpan, (uint)rdata.VirtualAddress, tdRva, maxVfuncs);
            results.Add(new ClassRttiInfo(decorated, DemangleSimple(decorated), vtables));
        }

        results.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.Ordinal));
        return results;
    }

    private static List<VtableInfo> FindVtablesForTypeDescriptor(
        PeImage pe,
        ReadOnlySpan<byte> rdataSpan,
        uint rdataVa,
        uint tdRva,
        int maxVfuncs)
    {
        var vtables = new List<VtableInfo>();
        Span<byte> tdNeedle = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(tdNeedle, tdRva);
        Span<byte> colVaNeedle = stackalloc byte[8];

        var cpos = 0;
        while (cpos < rdataSpan.Length)
        {
            var rel = rdataSpan.Slice(cpos).IndexOf(tdNeedle);
            if (rel < 0) break;
            var cidx = cpos + rel;
            cpos = cidx + 4;

            // CompleteObjectLocator layout (x64, signature == 1):
            // +0x00 signature (1), +0x04 offset, +0x08 cdOffset, +0x0C pTypeDescriptor (RVA),
            // +0x10 pClassDescriptor (RVA), +0x14 pSelf (RVA)
            if (cidx < 12 || cidx + 12 > rdataSpan.Length) continue;
            var colOff = cidx - 12;
            var sig = BinaryPrimitives.ReadUInt32LittleEndian(rdataSpan.Slice(colOff, 4));
            if (sig != 1) continue;
            var objOffset = BinaryPrimitives.ReadUInt32LittleEndian(rdataSpan.Slice(colOff + 4, 4));
            var pTd = BinaryPrimitives.ReadUInt32LittleEndian(rdataSpan.Slice(colOff + 12, 4));
            var pSelf = BinaryPrimitives.ReadUInt32LittleEndian(rdataSpan.Slice(colOff + 20, 4));
            var colRva = rdataVa + (uint)colOff;
            if (pTd != tdRva || pSelf != colRva) continue;

            // Find pointer to CompleteObjectLocator VA in .rdata (immediately precedes vtable[0])
            BinaryPrimitives.WriteUInt64LittleEndian(colVaNeedle, pe.ImageBase + colRva);
            var vpos = 0;
            while (vpos < rdataSpan.Length)
            {
                var vrel = rdataSpan.Slice(vpos).IndexOf(colVaNeedle);
                if (vrel < 0) break;
                var vidx = vpos + vrel;
                vpos = vidx + 8;

                var vtableRva = rdataVa + (uint)vidx + 8;
                var funcs = new List<uint>();
                for (var i = 0; i < maxVfuncs; i++)
                {
                    var slotOff = vidx + 8 + i * 8;
                    if (slotOff + 8 > rdataSpan.Length) break;
                    var va = BinaryPrimitives.ReadUInt64LittleEndian(rdataSpan.Slice(slotOff, 8));
                    if (!pe.IsTextVa(va)) break;
                    funcs.Add((uint)(va - pe.ImageBase));
                }
                if (funcs.Count > 0)
                    vtables.Add(new VtableInfo(vtableRva, objOffset, funcs));
            }
        }

        return vtables;
    }

    /// <summary>Converts e.g. <c>.?AVOdradekArmStateSleep@DSOdradekArmComponent@@</c> to <c>DSOdradekArmComponent::OdradekArmStateSleep</c>.</summary>
    public static string DemangleSimple(string decorated)
    {
        if (!decorated.StartsWith(".?AV", StringComparison.Ordinal) || !decorated.EndsWith("@@", StringComparison.Ordinal))
            return decorated;
        var inner = decorated[4..^2];
        var parts = inner.Split('@', StringSplitOptions.RemoveEmptyEntries);
        Array.Reverse(parts);
        return string.Join("::", parts);
    }
}
