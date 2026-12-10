using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace OdradekSharp.Exe;

/// <summary>
/// Thin wrapper around .NET's built-in <see cref="PEReader"/> providing RVA/offset conversion
/// and <c>.pdata</c> <c>RUNTIME_FUNCTION</c> + <c>UNW_FLAG_CHAININFO</c> chunk resolution.
/// </summary>
public sealed class PeImage
{
    public readonly record struct RuntimeFunction(uint BeginRva, uint EndRva, uint UnwindInfoRva);

    public string Path { get; }
    public byte[] Data { get; }
    public ulong ImageBase { get; }
    public IReadOnlyList<SectionHeader> Sections { get; }
    public SectionHeader TextSection { get; }
    public SectionHeader RdataSection { get; }
    public IReadOnlyList<RuntimeFunction> RuntimeFunctions => _pdata;

    private readonly List<RuntimeFunction> _pdata = [];
    private readonly Dictionary<uint, List<RuntimeFunction>> _chunksByRoot = [];

    public PeImage(string path)
    {
        Path = path;
        Data = File.ReadAllBytes(path);

        using var ms = new MemoryStream(Data, writable: false);
        using var pe = new PEReader(ms);
        var headers = pe.PEHeaders;
        if (headers.PEHeader is null || headers.PEHeader.Magic != PEMagic.PE32Plus)
            throw new InvalidDataException($"Expected PE32+ (64-bit) image: {path}");

        ImageBase = headers.PEHeader.ImageBase;
        Sections = headers.SectionHeaders;
        TextSection = Sections.First(s => s.Name == ".text");
        RdataSection = Sections.First(s => s.Name == ".rdata");

        var pdataIdx = -1;
        for (var i = 0; i < Sections.Count; i++)
            if (Sections[i].Name == ".pdata") { pdataIdx = i; break; }
        if (pdataIdx >= 0)
            LoadPdata(Sections[pdataIdx]);
    }

    public bool TryRvaToOffset(uint rva, out int offset)
    {
        foreach (var s in Sections)
        {
            var va = (uint)s.VirtualAddress;
            var size = (uint)s.SizeOfRawData;
            if (rva >= va && rva < va + size)
            {
                offset = s.PointerToRawData + (int)(rva - va);
                return offset >= 0 && offset < Data.Length;
            }
        }
        offset = -1;
        return false;
    }

    public bool TryOffsetToRva(int offset, out uint rva)
    {
        if (offset >= 0)
        {
            foreach (var s in Sections)
            {
                if (offset >= s.PointerToRawData && offset < s.PointerToRawData + s.SizeOfRawData)
                {
                    rva = (uint)(s.VirtualAddress + (offset - s.PointerToRawData));
                    return true;
                }
            }
        }
        rva = 0;
        return false;
    }

    public bool IsTextRva(uint rva) =>
        rva >= (uint)TextSection.VirtualAddress &&
        rva < (uint)TextSection.VirtualAddress + (uint)Math.Max(TextSection.VirtualSize, TextSection.SizeOfRawData);

    public bool IsTextVa(ulong va) =>
        va >= ImageBase + (uint)TextSection.VirtualAddress &&
        va < ImageBase + (uint)TextSection.VirtualAddress + (uint)TextSection.VirtualSize;

    public ReadOnlySpan<byte> ReadRva(uint rva, int length)
    {
        if (!TryRvaToOffset(rva, out var off) || off + length > Data.Length)
            return ReadOnlySpan<byte>.Empty;
        return Data.AsSpan(off, length);
    }

    public bool TryFindRuntimeFunction(uint rva, out RuntimeFunction func)
    {
        int lo = 0, hi = _pdata.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var f = _pdata[mid];
            if (rva < f.BeginRva) hi = mid - 1;
            else if (rva >= f.EndRva) lo = mid + 1;
            else { func = f; return true; }
        }
        func = default;
        return false;
    }

    /// <summary>
    /// Returns all <c>.pdata</c> chunks belonging to the function starting at <paramref name="rootRva"/>
    /// (the primary chunk plus any chained <c>UNW_FLAG_CHAININFO</c> chunks).
    /// </summary>
    public IReadOnlyList<RuntimeFunction> GetFunctionChunks(uint rootRva)
    {
        if (_chunksByRoot.TryGetValue(rootRva, out var list))
            return list;
        if (TryFindRuntimeFunction(rootRva, out var rf))
            return [rf];
        return [new RuntimeFunction(rootRva, rootRva + 0x60, 0)];
    }

    private void LoadPdata(SectionHeader pdata)
    {
        var span = Data.AsSpan(pdata.PointerToRawData, pdata.SizeOfRawData);
        for (var i = 0; i + 12 <= span.Length; i += 12)
        {
            var begin = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(i, 4));
            var end = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(i + 4, 4));
            var unwind = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(i + 8, 4));
            if (begin == 0 && end == 0) break;
            _pdata.Add(new RuntimeFunction(begin, end, unwind));
        }

        foreach (var rf in _pdata)
        {
            var root = ResolveChainRoot(rf);
            if (!_chunksByRoot.TryGetValue(root, out var list))
                _chunksByRoot[root] = list = [];
            list.Add(rf);
        }
    }

    private uint ResolveChainRoot(RuntimeFunction rf)
    {
        var cur = rf;
        for (var guard = 0; guard < 8; guard++)
        {
            if (!TryRvaToOffset(cur.UnwindInfoRva, out var off) || off + 4 > Data.Length)
                return cur.BeginRva;
            var flags = Data[off] >> 3;
            const int UnwFlagChainInfo = 0x04;
            if ((flags & UnwFlagChainInfo) == 0)
                return cur.BeginRva;

            var countOfCodes = Data[off + 2];
            var alignedCodes = (countOfCodes + 1) & ~1;
            var chainOff = off + 4 + alignedCodes * 2;
            if (chainOff + 12 > Data.Length)
                return cur.BeginRva;

            var parentBegin = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(chainOff, 4));
            var parentEnd = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(chainOff + 4, 4));
            var parentUnwind = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(chainOff + 8, 4));
            if (parentBegin == 0 || parentBegin == cur.BeginRva)
                return cur.BeginRva;
            cur = new RuntimeFunction(parentBegin, parentEnd, parentUnwind);
        }
        return cur.BeginRva;
    }
}
