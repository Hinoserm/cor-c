using Corsac.Lang.Ir;
using Corsac.Lang.Pe;

namespace Corsac.Lang.Elf;

/// <summary>
/// A SHARED IMAGE'S CONTRACT, AGREED WITH THE IMAGES LINKED OVER IT. A shared
/// object or a runtime DLL this toolchain links exports its units' native ABI
/// contract (TargetContract, the .corsac.abi bytes a link consumes) as
/// read-only data under one name, `__corsac_abi`; a link over such a library
/// reads it back from the library's file and refuses the library whose
/// metadata layout (the contract's version) or slot encoding
/// (--absolute-slots) is not its objects': a program built with one layout
/// over a runtime built with another linked cleanly and read the runtime's
/// descriptors as garbage at its first type test. A library of ours that
/// exports no contract was linked before it was carried, and is older than
/// the relative metadata: refused, to be linked again.
/// </summary>
public static class LibraryContract
{
    /// <summary>The exported name the contract's bytes lie at.</summary>
    public const string Symbol = "__corsac_abi";

    /// <summary>The contract the objects' units carry, or null for none (assembly alone).</summary>
    public static byte[]? Of(IEnumerable<(string Name, ObjectFile Object)> inputs)
    {
        foreach ((_, ObjectFile o) in inputs)
            foreach (Section s in o.Sections)
                if (s.Name == TargetContract.SectionName && s.Bytes.Count == TargetContract.Size)
                    return s.Bytes.ToArray();
        return null;
    }

    /// <summary>
    /// The object a shared link adds to export its contract: `__corsac_abi`,
    /// the contract's bytes in read-only data. Null when the inputs carry none.
    /// </summary>
    public static (string Name, ObjectFile Object)? Carrier(IEnumerable<(string Name, ObjectFile Object)> inputs)
    {
        if (Of(inputs) is not byte[] contract) return null;
        ObjectFile carrier = new();
        Section data = new(".rodata.corsac.abi", SectionKind.ReadOnlyData) { Align = 4 };
        data.Bytes.AddRange(contract);
        carrier.Sections.Add(data);
        carrier.Symbols.Add(new Symbol { Name = Symbol, Section = data, Offset = 0, Size = contract.Length, Global = true });
        return ("the image's contract", carrier);
    }

    /// <summary>
    /// The libraries a link is over, each of ours held to the objects'
    /// contract: its layout version and its slot encoding. `pe`: the
    /// libraries are DLLs (every one a runtime DLL of ours, --windows
    /// --dynamic); else shared objects, ours by DT_CORSAC_IMAGE, any other
    /// (a C library) left alone.
    /// </summary>
    public static void Agree(IEnumerable<(string Name, ObjectFile Object)> inputs, IEnumerable<string> libraries, bool pe)
    {
        if (Of(inputs) is not byte[] mine) return;
        bool myAbsolute = TargetContract.MadeWithAbsoluteSlots(mine);
        List<string> errors = new();
        foreach (string path in libraries.Distinct(StringComparer.Ordinal))
        {
            byte[] bytes;
            try { bytes = File.ReadAllBytes(path); }
            catch (IOException e) { errors.Add(path + ": " + e.Message); continue; }
            if (!pe && !ElfReader.IsCorsacImage(bytes)) continue;
            byte[]? theirs = pe ? PeReader.ExportedBytes(bytes, Symbol, TargetContract.Size) : ElfReader.ExportedBytes(bytes, Symbol, TargetContract.Size);
            string name = Path.GetFileName(path);
            if (theirs is null)
            {
                errors.Add(name + ": linked before the relative metadata (it exports no " + Symbol + "): build it again with this toolchain");
                continue;
            }
            if (!theirs.AsSpan(0, 4).SequenceEqual("CABI"u8))
            {
                errors.Add(name + ": its " + Symbol + " is no native ABI contract");
                continue;
            }
            if (TargetContract.VersionFault(theirs) is string old)
            {
                errors.Add(name + ": " + old);
                continue;
            }
            bool absolute = TargetContract.MadeWithAbsoluteSlots(theirs);
            if (absolute != myAbsolute)
                errors.Add(name + ": its vtable slots are " + (absolute ? "absolute" : "relative") + ", and this image's "
                    + (myAbsolute ? "absolute" : "relative") + " (build the library and the image both with --absolute-slots, or neither)");
        }
        if (errors.Count != 0) throw new LinkException(errors);
    }
}
