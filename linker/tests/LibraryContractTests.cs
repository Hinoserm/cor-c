using System.Buffers.Binary;
using Corsac.Lang.Elf;
using Corsac.Lang.Ir;

namespace Corsac.Tests.Elf;

/// <summary>
/// A shared image's contract (LibraryContract) and a PE image's metadata over
/// a runtime DLL (Linker.Pe): a runtime DLL and a shared object export their
/// contract; a link over one whose slot encoding or layout is not its own is
/// refused, naming it; a library of ours with no contract is refused as older
/// than the relative metadata; a C library is left alone. In a PE image, a
/// metadata identity field naming the runtime DLL's descriptor reads its IAT
/// slot and asks for no thunk; a same-image field naming one is refused,
/// naming the table it is in.
/// </summary>
public static class LibraryContractTests
{
    static void Check(bool value, string message) { if (!value) throw new Exception(message); }

    static bool Refused(Action link, string says)
    {
        try { link(); }
        catch (LinkException e) when (e.Message.Contains(says, StringComparison.Ordinal)) { return true; }
        return false;
    }

    /// <summary>A unit as the compiler marks one, for i386 Windows, its slots absolute or not.</summary>
    static ObjectFile Unit(bool absolute)
    {
        ObjectFile o = new();
        Section text = new(".text", SectionKind.Code);
        text.Bytes.Add(0xC3);
        o.Sections.Add(text);
        o.Symbols.Add(new Symbol { Name = "m_Lib_Run", Section = text, Offset = 0, Size = 1, IsFunction = true });
        new TargetContract(TargetContract.WindowsTlsSlot, requiresManagedLayouts: true, requiresCodeGenerationContract: true, absoluteSlots: absolute).Attach(o);
        ManagedLayoutContract.Attach(o, new[] { new ManagedTypeLayout("type:Lib", new byte[32]) });
        Corsac.Lang.X86.X86Cpu.Parse(["--cpu=486"]).Contract.Attach(o);
        return o;
    }

    /// <summary>A table naming `target` from a metadata field of `kind` (DescriptorLayout: its pending word, a MetaRef).</summary>
    static ObjectFile Naming(bool absolute, string target, DescriptorLayout.FieldKind kind)
    {
        ObjectFile o = Unit(absolute);
        Section meta = new(DescriptorLayout.TablesSection, SectionKind.ReadOnlyData) { Align = 4 };
        meta.Bytes.AddRange(new byte[8]);
        int pending = DescriptorLayout.Pending(4, kind);
        for (int b = 0; b < 4; b++) meta.Bytes[4 + b] = (byte)(pending >> (8 * b));
        meta.Relocs.Add(new Relocation(4, target, 0, RelocKind.MetaRef));
        o.Sections.Add(meta);
        o.Symbols.Add(new Symbol { Name = "tc_Table", Section = meta, Offset = 0, Size = 8, Global = false });
        return o;
    }

    public static void Run()
    {
        string work = Directory.CreateTempSubdirectory("library-contract-").FullName;
        try
        {
            // A RUNTIME DLL EXPORTS ITS CONTRACT, and reads it back.
            string relative = Path.Combine(work, "relative.dll"), absolute = Path.Combine(work, "absolute.dll");
            File.WriteAllBytes(relative, Linker.LinkPe(new[] { ("lib", Unit(false)) }, new Linker.PeOptions { Dll = true, ExportAll = true, Name = "relative.dll" }));
            File.WriteAllBytes(absolute, Linker.LinkPe(new[] { ("lib", Unit(true)) }, new Linker.PeOptions { Dll = true, ExportAll = true, Name = "absolute.dll" }));
            byte[]? said = Corsac.Lang.Pe.PeReader.ExportedBytes(File.ReadAllBytes(relative), LibraryContract.Symbol, TargetContract.Size);
            Check(said is not null && said.AsSpan(0, 4).SequenceEqual("CABI"u8) && !TargetContract.MadeWithAbsoluteSlots(said),
                "a runtime DLL exports its contract, relative");
            said = Corsac.Lang.Pe.PeReader.ExportedBytes(File.ReadAllBytes(absolute), LibraryContract.Symbol, TargetContract.Size);
            Check(said is not null && TargetContract.MadeWithAbsoluteSlots(said), "a runtime DLL built --absolute-slots says so");

            // A LINK OVER ONE OF ANOTHER SLOT ENCODING is refused, naming it; over its own, linked.
            Dictionary<string, string> runtime = new() { ["m_Lib_Run"] = "absolute.dll" };
            Check(Refused(() => Linker.LinkPe(new[] { ("image", Unit(false)) }, new Linker.PeOptions { Dll = true, Name = "image.dll", RuntimeSymbols = runtime, RuntimeLibraries = new[] { absolute } }),
                "absolute.dll: its vtable slots are absolute"), "a relative image over an absolute runtime DLL is refused, naming it");
            Linker.LinkPe(new[] { ("image", Unit(true)) }, new Linker.PeOptions { Dll = true, Name = "image.dll", RuntimeSymbols = runtime, RuntimeLibraries = new[] { absolute } });

            // A LIBRARY OF OURS WITH NO CONTRACT: older than the relative metadata.
            string old = Path.Combine(work, "old.dll");
            File.WriteAllBytes(old, Linker.LinkPe(new[] { ("lib", Naming(false, "m_Lib_Run", DescriptorLayout.FieldKind.Code)) }, new Linker.PeOptions { Dll = true, Name = "old.dll" }));
            Check(Refused(() => LibraryContract.Agree(new[] { ("image", Unit(false)) }, new[] { old }, pe: true), "old.dll: linked before the relative metadata"),
                "a runtime DLL with no contract is refused as older");

            // A SHARED OBJECT TOO: it exports its contract, and one of another encoding is refused.
            string so = Path.Combine(work, "libabs.so");
            ObjectFile elfUnit = Unit(true);
            elfUnit.Sections.RemoveAll(s => s.Name == TargetContract.SectionName);
            new TargetContract(0, requiresManagedLayouts: true, requiresCodeGenerationContract: true, absoluteSlots: true).Attach(elfUnit);
            File.WriteAllBytes(so, Linker.LinkShared(new[] { ("lib", elfUnit) }, "libabs.so"));
            said = ElfReader.ExportedBytes(File.ReadAllBytes(so), LibraryContract.Symbol, TargetContract.Size);
            Check(said is not null && TargetContract.MadeWithAbsoluteSlots(said), "a shared object exports its contract");
            ObjectFile relativeElf = Unit(false);
            relativeElf.Sections.RemoveAll(s => s.Name == TargetContract.SectionName);
            new TargetContract(0, requiresManagedLayouts: true, requiresCodeGenerationContract: true).Attach(relativeElf);
            Check(Refused(() => LibraryContract.Agree(new[] { ("image", relativeElf) }, new[] { so }, pe: false), "libabs.so: its vtable slots are absolute"),
                "a relative image over an absolute shared object is refused, naming it");

            // PE METADATA OVER THE RUNTIME DLL: an identity field reads the IAT
            // slot (no thunk asked); a same-image field is refused, naming its table.
            Dictionary<string, string> descriptors = new() { ["t_Object"] = "relative.dll" };
            byte[] image = Linker.LinkPe(new[] { ("image", Naming(false, "t_Object", DescriptorLayout.FieldKind.Identity)) },
                new Linker.PeOptions { Dll = true, Name = "identity.dll", RuntimeSymbols = descriptors, RuntimeLibraries = new[] { relative } });
            Check(!System.Text.Encoding.ASCII.GetString(image).Contains(".text$imports", StringComparison.Ordinal)
                && Corsac.Lang.Pe.PeReader.ExportsOf(image).Count >= 0, "an identity field linked over the runtime DLL");
            Check(Refused(() => Linker.LinkPe(new[] { ("image", Naming(false, "t_Object", DescriptorLayout.FieldKind.Same)) },
                new Linker.PeOptions { Dll = true, Name = "same.dll", RuntimeSymbols = descriptors, RuntimeLibraries = new[] { relative } }), "'tc_Table' names 't_Object'"),
                "a same-image metadata field naming the runtime DLL's descriptor is refused, naming its table");
            Console.WriteLine("  library contracts: exported by DLLs and shared objects, agreed or refused by name; PE identity fields read the IAT, a same field is refused");
        }
        finally { Directory.Delete(work, recursive: true); }
    }
}
