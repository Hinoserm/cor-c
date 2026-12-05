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

    /// <summary>The library's method, mangled as Lowering mangles one (its return's `_r$`): a name of ours.</summary>
    const string LibRun = "m_Lib_Run_0_r$V$Void";

    /// <summary>LibraryContract.Agree as a link calls it: the objects' contract, the objects, the libraries.</summary>
    static void Agree((string, ObjectFile)[] inputs, string[] libraries, bool pe) => LibraryContract.Agree(LibraryContract.Of(inputs), inputs, libraries, pe);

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
        o.Symbols.Add(new Symbol { Name = LibRun, Section = text, Offset = 0, Size = 1, IsFunction = true });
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
        text.Relocs.Add(new Relocation(1, LibRun, -4, RelocKind.Rel32));
        o.Sections.Add(text);
        o.Symbols.Add(new Symbol { Name = "m_User_Run", Section = text, Offset = 0, Size = 6, IsFunction = true });
        o.Symbols.Add(new Symbol { Name = LibRun });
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

    /// <summary>The same unit for Linux (no thread-block claim of Windows'): what a shared object is linked from.</summary>
    static ObjectFile ElfUnit(bool absolute)
    {
        ObjectFile o = Unit(absolute);
        o.Sections.RemoveAll(s => s.Name == TargetContract.SectionName);
        new TargetContract(0, requiresManagedLayouts: true, requiresCodeGenerationContract: true, absoluteSlots: absolute).Attach(o);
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
            // AN OLDER LAYOUT IS REFUSED BY ITS VERSION: version 1's argument
            // tables were measured from their start (TargetContract.Version).
            foreach ((uint version, string named) in new[] { (0u, "contract version 0"), (1u, "contract version 1"), (TargetContract.Version + 1, "unsupported") })
            {
                byte[] contract = new byte[TargetContract.Size];
                BinaryPrimitives.WriteUInt32LittleEndian(contract.AsSpan(4), version);
                Check(TargetContract.VersionFault(contract) is string fault && fault.Contains(named, StringComparison.Ordinal), "contract version " + version + " refused, naming it");
            }
            byte[] current = new byte[TargetContract.Size];
            BinaryPrimitives.WriteUInt32LittleEndian(current.AsSpan(4), TargetContract.Version);
            Check(TargetContract.VersionFault(current) is null, "this layout's version taken");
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
            Dictionary<string, string> runtime = new() { [LibRun] = "absolute.dll" };
            Check(Refused(() => Linker.LinkPe(new[] { ("image", User(false)) }, new Linker.PeOptions { Dll = true, Name = "image.dll", RuntimeSymbols = runtime, RuntimeLibraries = new[] { absolute } }),
                "absolute.dll: its vtable slots are absolute"), "a relative image over an absolute runtime DLL is refused, naming it");
            Linker.LinkPe(new[] { ("image", User(true)) }, new Linker.PeOptions { Dll = true, Name = "image.dll", RuntimeSymbols = runtime, RuntimeLibraries = new[] { absolute } });
            // An assembled stub's contract claims nothing (NoTlsClaim): the units' says.
            ObjectFile stub = new();
            new TargetContract(TargetContract.NoTlsClaim).Attach(stub);
            Agree(new[] { ("stub", stub), ("image", User(true)) }, new[] { absolute }, pe: true);
            Check(Refused(() => Agree(new[] { ("stub", stub), ("image", User(false)) }, new[] { absolute }, pe: true), "absolute.dll: its vtable slots are absolute"),
                "a relative image with a stub first, over an absolute runtime DLL, is still refused");
            Check(LibraryContract.Of(new[] { ("stub", stub), ("image", User(true)) }) is { } units && TargetContract.MadeWithAbsoluteSlots(units),
                "an assembled stub's contract taken for the units'");
            // Alone, a stub's contract is the image's -- and claims nothing, agreeing with anything.
            Agree(new[] { ("stub", stub) }, new[] { absolute }, pe: true);
            // AN ORDINARY DLL BESIDE THE RUNTIME DLL (its [DllExport]s no managed name), used: left alone.
            ObjectFile plain = new();
            Section plainText = new(".text", SectionKind.Code);
            plainText.Bytes.Add(0xC3);
            plain.Sections.Add(plainText);
            plain.Symbols.Add(new Symbol { Name = "Add", Section = plainText, Offset = 0, Size = 1, IsFunction = true });
            string ordinary = Path.Combine(work, "ordinary.dll");
            File.WriteAllBytes(ordinary, Linker.LinkPe(new[] { ("plain", plain) }, new Linker.PeOptions { Dll = true, ExportAll = true, Name = "ordinary.dll" }));
            ObjectFile callsAdd = User(false);
            callsAdd.Symbols.Add(new Symbol { Name = "Add" });
            // Beside the runtime DLL, both used: the runtime DLL is held to the contract, the ordinary one left alone.
            Agree(new[] { ("image", callsAdd) }, new[] { relative, ordinary }, pe: true);
            string refusal = "";
            try { Agree(new[] { ("image", callsAdd) }, new[] { absolute, ordinary }, pe: true); }
            catch (LinkException e) { refusal = e.Message; }
            Check(refusal.Contains("absolute.dll: its vtable slots are absolute", StringComparison.Ordinal) && !refusal.Contains("ordinary.dll", StringComparison.Ordinal),
                "beside an ordinary DLL, the runtime DLL alone is held to the contract: " + refusal);
            // A shared object not ours: one of ours with its DT_CORSAC_IMAGE
            // tag made another (an OS tag no reader knows), so it is any
            // linker's -- used, of the other slot encoding, and left alone.
            string foreign = Path.Combine(work, "libforeign.so");
            byte[] foreignBytes = Linker.LinkShared(new[] { ("lib", ElfUnit(true)) }, "libforeign.so");
            byte[] tag = { 0x09, 0x0C, 0x00, 0x60, 0, 0, 0, 0 };
            int tagAt = foreignBytes.AsSpan().IndexOf(tag);
            Check(tagAt >= 0 && ElfReader.IsCorsacImage(foreignBytes), "a shared object of ours carries DT_CORSAC_IMAGE");
            foreignBytes[tagAt] = 0xFF;
            foreignBytes[tagAt + 1] = 0x0B;
            File.WriteAllBytes(foreign, foreignBytes);
            Check(!ElfReader.IsCorsacImage(File.ReadAllBytes(foreign)) && ElfReader.ExportsOf(foreignBytes).Contains(LibRun),
                "the patched shared object is no image of ours, and exports the name the image uses");
            // A FOREIGN DLL, NO CONTRACT, its names a C library's (z_deflate, m_alloc), used: left alone.
            ObjectFile zlib = new();
            Section zText = new(".text", SectionKind.Code);
            zText.Bytes.AddRange(new byte[] { 0xC3, 0xC3 });
            zlib.Sections.Add(zText);
            zlib.Symbols.Add(new Symbol { Name = "z_deflate", Section = zText, Offset = 0, Size = 1, IsFunction = true });
            zlib.Symbols.Add(new Symbol { Name = "m_alloc", Section = zText, Offset = 1, Size = 1, IsFunction = true });
            string zdll = Path.Combine(work, "zlibish.dll");
            File.WriteAllBytes(zdll, Linker.LinkPe(new[] { ("zlib", zlib) }, new Linker.PeOptions { Dll = true, ExportAll = true, Name = "zlibish.dll" }));
            ObjectFile usesZ = User(false);
            usesZ.Symbols.Add(new Symbol { Name = "z_deflate" });
            usesZ.Symbols.Add(new Symbol { Name = "m_alloc" });
            Agree(new[] { ("image", usesZ) }, new[] { zdll }, pe: true);
            Agree(new[] { ("image", User(false, 0)) }, new[] { foreign }, pe: false);
            // A DLL OF OURS KNOWN BY ITS CONTRACT ALONE: the only name the
            // image takes from it is no managed one, and it is held to it.
            ObjectFile contracted = Unit(true);
            Section addText = new(".text.add", SectionKind.Code);
            addText.Bytes.Add(0xC3);
            contracted.Sections.Add(addText);
            contracted.Symbols.Add(new Symbol { Name = "Add", Section = addText, Offset = 0, Size = 1, IsFunction = true });
            string contractedDll = Path.Combine(work, "contracted.dll");
            File.WriteAllBytes(contractedDll, Linker.LinkPe(new[] { ("lib", contracted) }, new Linker.PeOptions { Dll = true, ExportAll = true, Name = "contracted.dll" }));
            ObjectFile onlyAdd = User(false);
            onlyAdd.Symbols.RemoveAll(sym => sym.Name == LibRun);
            onlyAdd.Symbols.Add(new Symbol { Name = "Add" });
            Check(Refused(() => Agree(new[] { ("image", onlyAdd) }, new[] { contractedDll }, pe: true), "contracted.dll: its vtable slots are absolute"),
                "a DLL exporting its contract is held to it whatever names the image takes from it");
            // A CONTRACT HANDED TO A LINK must be the one its objects carry.
            byte[] relativeContract = LibraryContract.Of(new[] { ("image", User(false, 0)) })!;
            Check(Refused(() => Linker.LinkShared(new[] { ("lib", ElfUnit(true)) }, "libmixed.so", contract: relativeContract), "the contract handed to the link is not the one its objects carry"),
                "a link handed another contract than its objects carry");
            // A LIBRARY THAT CANNOT BE READ: refused, naming it.
            Check(Refused(() => Agree(new[] { ("image", User(false)) }, new[] { Path.Combine(work, "gone.dll") }, pe: true), "gone.dll"),
                "a library that is not there is not refused by name");
            // A LIBRARY OFFERED AND NOT USED says nothing of the image.
            ObjectFile alone = User(false);
            alone.Symbols.RemoveAll(sym => sym.Name == LibRun);
            alone.Sections[0].Relocs.Clear();
            Agree(new[] { ("image", alone) }, new[] { absolute }, pe: true);

            // A LIBRARY OF OURS WITH NO CONTRACT: older than the relative metadata.
            string old = Path.Combine(work, "old.dll");
            Uncontracted(relative, old);
            Check(Refused(() => Agree(new[] { ("image", User(false)) }, new[] { old }, pe: true), "old.dll: linked before the relative metadata"),
                "a runtime DLL with no contract is refused as older");

            // A SHARED OBJECT TOO: it exports its contract, and one of another encoding is refused.
            string so = Path.Combine(work, "libabs.so");
            File.WriteAllBytes(so, Linker.LinkShared(new[] { ("lib", ElfUnit(true)) }, "libabs.so"));
            said = ElfReader.ExportedBytes(File.ReadAllBytes(so), LibraryContract.Symbol, TargetContract.Size);
            Check(said is not null && TargetContract.MadeWithAbsoluteSlots(said), "a shared object exports its contract");
            Check(Refused(() => Agree(new[] { ("image", User(false, 0)) }, new[] { so }, pe: false), "libabs.so: its vtable slots are absolute"),
                "a relative image over an absolute shared object is refused, naming it");
            Agree(new[] { ("image", User(true, 0)) }, new[] { so }, pe: false);
            // A SHARED OBJECT OF ASSEMBLY ALONE: its contract claims nothing, and agrees with any image.
            ObjectFile assembled = new();
            Section asmText = new(".text", SectionKind.Code);
            asmText.Bytes.Add(0xC3);
            assembled.Sections.Add(asmText);
            assembled.Symbols.Add(new Symbol { Name = LibRun, Section = asmText, Offset = 0, Size = 1, IsFunction = true });
            new TargetContract(TargetContract.NoTlsClaim).Attach(assembled);
            string stubSo = Path.Combine(work, "libstub.so");
            File.WriteAllBytes(stubSo, Linker.LinkShared(new[] { ("stub", assembled) }, "libstub.so"));
            Check(ElfReader.ExportedBytes(File.ReadAllBytes(stubSo), LibraryContract.Symbol, TargetContract.Size) is { } stubSaid && LibraryContract.ClaimsNothing(stubSaid),
                "a shared object of assembly alone exports its stub's contract");
            Agree(new[] { ("image", User(true, 0)) }, new[] { stubSo }, pe: false);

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
            Symbol run = calling.Symbols.First(sym => sym.Name == LibRun);
            calling.Symbols[calling.Symbols.IndexOf(run)] = new Symbol { Name = run.Name, Section = run.Section, Offset = 0, Size = 6, IsFunction = true };
            byte[] called = Linker.LinkPe(new[] { ("image", calling) },
                new Linker.PeOptions { Dll = true, Name = "called.dll", RuntimeSymbols = descriptors, RuntimeLibraries = new[] { relative } });
            Check(Thunks(called) - Thunks(image) == 1 && Thunks(image) == 0, "an import named only by identity fields has a thunk (" + Thunks(image) + ", " + Thunks(called) + ")");
            Check(Refused(() => Linker.LinkPe(new[] { ("image", Naming(false, "t_Object", DescriptorLayout.FieldKind.Same)) },
                new Linker.PeOptions { Dll = true, Name = "same.dll", RuntimeSymbols = descriptors, RuntimeLibraries = new[] { relative } }), "'tc_Table' names 't_Object'"),
                "a same-image metadata field naming the runtime DLL's descriptor is refused, naming its table");
            // CORC LINK REFUSES A WINDOWS OBJECT in an ELF image, before the
            // contracts it reads that from are taken out (ObjectLinkCommand).
            string winObject = Path.Combine(work, "win.o");
            ElfWriter.WriteObjectFile(Unit(false), winObject);
            TextWriter saved = Console.Error;
            StringWriter stderr = new();
            int code;
            try { Console.SetError(stderr); code = Corsac.ObjectLinkCommand.Run(new[] { winObject, "--shared", "-o", Path.Combine(work, "win.so") }); }
            catch (LinkException e) { stderr.Write(e.Message); code = 1; }
            finally { Console.SetError(saved); }
            Check(code != 0 && stderr.ToString().Contains("was compiled for Windows", StringComparison.Ordinal),
                "corc link took a Windows object into an ELF image: " + stderr);
            // REFUSED BEFORE ANY PASS: the unused report, written by a pass
            // past the contracts' first reading, never made.
            string report = Path.Combine(work, "unused.txt");
            StringWriter earlyErr = new();
            try { Console.SetError(earlyErr); code = Corsac.ObjectLinkCommand.Run(new[] { winObject, "--entry", LibRun, "--unused-report", report, "-o", Path.Combine(work, "win2") }); }
            catch (LinkException e) { earlyErr.Write(e.Message); code = 1; }
            finally { Console.SetError(saved); }
            Check(code != 0 && earlyErr.ToString().Contains("was compiled for Windows", StringComparison.Ordinal) && !File.Exists(report),
                "a Windows object refused only after a pass ran: " + earlyErr);
            // And into a flat image, refused before any pass.
            StringWriter flatErr = new();
            try { Console.SetError(flatErr); code = Corsac.ObjectLinkCommand.Run(new[] { winObject, "--flat", "--entry", LibRun, "-o", Path.Combine(work, "win.bin") }); }
            catch (LinkException e) { flatErr.Write(e.Message); code = 1; }
            finally { Console.SetError(saved); }
            Check(code != 0 && flatErr.ToString().Contains("was compiled for Windows", StringComparison.Ordinal),
                "corc link took a Windows object into a flat image: " + flatErr);
            Console.WriteLine("  library contracts: exported by DLLs and shared objects, agreed or refused by name; PE identity fields read the IAT, a same field is refused");
        }
        finally { Directory.Delete(work, recursive: true); }
    }
}
