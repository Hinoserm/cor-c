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

    /// <summary>
    /// An image's unit that calls the library's m_Lib_Run, which it does not
    /// define: what makes a library one the link uses (LibraryContract.Agree).
    /// `tls`: the contract's thread-block model (Windows', or 0 for Linux).
    /// </summary>
    static ObjectFile User(bool absolute, uint tls = TargetContract.WindowsTlsSlot)
    {
        ObjectFile o = new();
        Section text = new(".text", SectionKind.Code);
        text.Bytes.AddRange(new byte[] { 0xE8, 0, 0, 0, 0, 0xC3 });
        text.Relocs.Add(new Relocation(1, "m_Lib_Run", -4, RelocKind.Rel32));
        o.Sections.Add(text);
        o.Symbols.Add(new Symbol { Name = "m_User_Run", Section = text, Offset = 0, Size = 6, IsFunction = true });
        o.Symbols.Add(new Symbol { Name = "m_Lib_Run" });
        new TargetContract(tls, requiresManagedLayouts: true, requiresCodeGenerationContract: true, absoluteSlots: absolute).Attach(o);
        ManagedLayoutContract.Attach(o, new[] { new ManagedTypeLayout("type:User", new byte[32]) });
        Corsac.Lang.X86.X86Cpu.Parse(["--cpu=486"]).Contract.Attach(o);
        return o;
    }

    /// <summary>A copy of a library with its contract's export name spoiled: one linked before the contract was carried.</summary>
    static void Uncontracted(string from, string to)
    {
        byte[] bytes = File.ReadAllBytes(from);
        byte[] name = System.Text.Encoding.ASCII.GetBytes(LibraryContract.Symbol + "\0");
        int at = bytes.AsSpan().IndexOf(name);
        Check(at >= 0, "the library names its contract's export");
        bytes[at + name.Length - 2] = (byte)'_';
        File.WriteAllBytes(to, bytes);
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
            Check(Refused(() => Linker.LinkPe(new[] { ("image", User(false)) }, new Linker.PeOptions { Dll = true, Name = "image.dll", RuntimeSymbols = runtime, RuntimeLibraries = new[] { absolute } }),
                "absolute.dll: its vtable slots are absolute"), "a relative image over an absolute runtime DLL is refused, naming it");
            Linker.LinkPe(new[] { ("image", User(true)) }, new Linker.PeOptions { Dll = true, Name = "image.dll", RuntimeSymbols = runtime, RuntimeLibraries = new[] { absolute } });
            // An assembled stub's contract claims nothing (NoTlsClaim): the units' says.
            ObjectFile stub = new();
            new TargetContract(TargetContract.NoTlsClaim).Attach(stub);
            Check(Refused(() => LibraryContract.Agree(new[] { ("stub", stub), ("image", User(false)) }, new[] { absolute }, pe: true), "absolute.dll: its vtable slots are absolute"),
                "an assembled stub's contract taken for the image's");
            // A LIBRARY OFFERED AND NOT USED says nothing of the image.
            ObjectFile alone = User(false);
            alone.Symbols.RemoveAll(sym => sym.Name == "m_Lib_Run");
            alone.Sections[0].Relocs.Clear();
            LibraryContract.Agree(new[] { ("image", alone) }, new[] { absolute }, pe: true);

            // A LIBRARY OF OURS WITH NO CONTRACT: older than the relative metadata.
            string old = Path.Combine(work, "old.dll");
            Uncontracted(relative, old);
            Check(Refused(() => LibraryContract.Agree(new[] { ("image", User(false)) }, new[] { old }, pe: true), "old.dll: linked before the relative metadata"),
                "a runtime DLL with no contract is refused as older");

            // A SHARED OBJECT TOO: it exports its contract, and one of another encoding is refused.
            string so = Path.Combine(work, "libabs.so");
            ObjectFile elfUnit = Unit(true);
            elfUnit.Sections.RemoveAll(s => s.Name == TargetContract.SectionName);
            new TargetContract(0, requiresManagedLayouts: true, requiresCodeGenerationContract: true, absoluteSlots: true).Attach(elfUnit);
            File.WriteAllBytes(so, Linker.LinkShared(new[] { ("lib", elfUnit) }, "libabs.so"));
            said = ElfReader.ExportedBytes(File.ReadAllBytes(so), LibraryContract.Symbol, TargetContract.Size);
            Check(said is not null && TargetContract.MadeWithAbsoluteSlots(said), "a shared object exports its contract");
            Check(Refused(() => LibraryContract.Agree(new[] { ("image", User(false, 0)) }, new[] { so }, pe: false), "libabs.so: its vtable slots are absolute"),
                "a relative image over an absolute shared object is refused, naming it");
            LibraryContract.Agree(new[] { ("image", User(true, 0)) }, new[] { so }, pe: false);

            // PE METADATA OVER THE RUNTIME DLL: an identity field reads the IAT
            // slot (no thunk asked); a same-image field is refused, naming its table.
            Dictionary<string, string> descriptors = new() { ["t_Object"] = "relative.dll" };
            byte[] image = Linker.LinkPe(new[] { ("image", Naming(false, "t_Object", DescriptorLayout.FieldKind.Identity)) },
                new Linker.PeOptions { Dll = true, Name = "identity.dll", RuntimeSymbols = descriptors, RuntimeLibraries = new[] { relative } });
            // No thunk: no `jmp [slot]` (FF 25) in the image; one where the same import is also called.
            static int Thunks(byte[] image) { int n = 0; for (int i = 0; i + 1 < image.Length; i++) if (image[i] == 0xFF && image[i + 1] == 0x25) n++; return n; }
            ObjectFile calling = Naming(false, "t_Object", DescriptorLayout.FieldKind.Identity);
            calling.Sections[0].Bytes.Clear();
            calling.Sections[0].Bytes.AddRange(new byte[] { 0xE8, 0, 0, 0, 0, 0xC3 });
            calling.Sections[0].Relocs.Add(new Relocation(1, "t_Object", -4, RelocKind.Rel32));
            Symbol run = calling.Symbols.First(sym => sym.Name == "m_Lib_Run");
            calling.Symbols[calling.Symbols.IndexOf(run)] = new Symbol { Name = run.Name, Section = run.Section, Offset = 0, Size = 6, IsFunction = true };
            byte[] called = Linker.LinkPe(new[] { ("image", calling) },
                new Linker.PeOptions { Dll = true, Name = "called.dll", RuntimeSymbols = descriptors, RuntimeLibraries = new[] { relative } });
            Check(Thunks(called) - Thunks(image) == 1, "an import named only by identity fields has a thunk (" + Thunks(image) + ", " + Thunks(called) + ")");
            Check(Refused(() => Linker.LinkPe(new[] { ("image", Naming(false, "t_Object", DescriptorLayout.FieldKind.Same)) },
                new Linker.PeOptions { Dll = true, Name = "same.dll", RuntimeSymbols = descriptors, RuntimeLibraries = new[] { relative } }), "'tc_Table' names 't_Object'"),
                "a same-image metadata field naming the runtime DLL's descriptor is refused, naming its table");
            Console.WriteLine("  library contracts: exported by DLLs and shared objects, agreed or refused by name; PE identity fields read the IAT, a same field is refused");
        }
        finally { Directory.Delete(work, recursive: true); }
    }
}
