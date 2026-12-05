#nullable enable
using Corsac.Lang.Elf;
using Corsac.Lang.Ir;
using Corsac.Lang.Lto;
using System.Globalization;

namespace Corsac;

/// <summary>Link previously compiled objects without invoking the frontend.</summary>
public static class ObjectLinkCommand
{
    public static int Run(string[] args, IUnitBackend? backend = null)
    {
        Linker.WritableAlign = 0;   // this link's alone
        Linker.ClassAlign = 0;
        string? output = null;
        string entry = "_start";
        ulong? baseAddress = null;
        ulong? physicalAddress = null;
        bool flat = false;
        // The image is the whole program: nothing outside it calls in or
        // throws. Flat and physically placed images are so by their nature;
        // an executable linked against no shared library is so when asked.
        bool closed = false;
        // A ring-1 module whose text the binder relocates (Linker.LinkModule): no GOT, direct calls into the kernel.
        bool relocatedText = false;
        string? map = null;
        bool shared = false;
        bool noUndefined = false;
        bool lto = true;
        string? backendPath = null;
        int importBytes = 1024 * 1024;
        List<string> paths = new();
        List<string> sharedLibraries = new();
        string? runpath = null;
        string? regionReport = null;
        string? unusedReport = null;
        // THE KERNEL AS A LIBRARY (KernelExports): --exports puts the
        // kernel's export table in its own file, a section nothing loads.
        // --kernel FILE links a module against such a kernel (Linker.LinkModule).
        bool exports = false;
        string? kernelPath = null, keepPath = null;
        List<string> cpuArguments = new();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--link-shared" or "--runpath")
            {
                if (++i == args.Length) return Fail("missing value for " + arg);
                if (arg == "--runpath") runpath = args[i]; else sharedLibraries.Add(args[i]);
                continue;
            }
            // The regions the link finds over every unit (RegionSolver): for
            // the boundaries whose names hold one of these, what is local and
            // what outlives them.
            if (arg == "--region-report")
            {
                if (++i == args.Length) return Fail("missing value for " + arg);
                regionReport = args[i];
                continue;
            }
            // The program's dead code (UnusedReport), into a file ("-": the
            // error stream), from the notes units compiled with the same flag left.
            // THE KERNEL AS A LIBRARY, ITS PUBLIC SURFACE ITS EXPORTS (PublicApi):
            // what C# lets another assembly name is exported and kept out of
            // line; nothing else of the kernel's own.
            if (arg == "--exports") { exports = true; continue; }
            if (arg is "--kernel" or "--keep")
            {
                if (++i == args.Length) return Fail("missing value for " + arg);
                if (arg == "--kernel") kernelPath = args[i]; else keepPath = args[i];
                continue;
            }
            // THE WAIT CHECK, as corc's own link takes it (InterruptNotes.WaitsFromHandlers):
            // a module's link checks the module's facts.
            if (arg is "--irq-waits" or "--wait-free-roots" or "--wait-free-stop" or "--irq-roots" or "--irq-stop")
            {
                if (++i == args.Length) return Fail("missing value for " + arg);
                if (arg == "--irq-waits") Switches.IrqWaits = args[i];
                else if (arg == "--wait-free-roots") Switches.WaitFreeRoots = args[i];
                else if (arg == "--irq-roots") Switches.IrqRoots = args[i];
                else if (arg == "--irq-stop") Switches.IrqStop = args[i];
                else Switches.WaitFreeStop = args[i];
                continue;
            }
            if (arg == "--irq-locks-report") { Switches.IrqLocksReport = true; continue; }
            if (arg == "--unused-report")
            {
                if (++i == args.Length) return Fail("missing value for " + arg);
                unusedReport = args[i];
                continue;
            }
            if (arg is "--cpu" or "--fpu")
            {
                if (++i == args.Length) return Fail("missing value for " + arg);
                cpuArguments.Add(arg); cpuArguments.Add(args[i]); continue;
            }
            if (arg.StartsWith("--cpu=") || arg.StartsWith("--fpu=")
                || Lang.X86.X86Cpu.IsSwitch(arg))
            { cpuArguments.Add(arg); continue; }
            if (arg is "-o" or "--entry" or "--base" or "--paddr" or "--data-align" or "--class-align" or "--lto-backend" or "--lto-import-bytes")
            {
                if (++i == args.Length) return Fail("missing value for " + arg);
                if (arg == "-o") output = args[i];
                else if (arg == "--entry") entry = args[i];
                else if (arg == "--lto-backend") backendPath = args[i];
                else if (arg == "--lto-import-bytes")
                {
                    if (!int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out importBytes)
                        || importBytes < 0 || importBytes > 16 * 1024 * 1024) return Fail("invalid LTO import budget");
                }
                else
                {
                    string number = args[i];
                    bool hex = number.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
                    if (!ulong.TryParse(hex ? number[2..] : number, hex ? NumberStyles.HexNumber : NumberStyles.None,
                        CultureInfo.InvariantCulture, out ulong address)) return Fail("invalid address " + number);
                    if (arg == "--base") baseAddress = address;
                    else if (arg == "--data-align")
                    {
                        // A power of two of whole pages: a large page's size.
                        if (address < Elf.PageSize || (address & (address - 1)) != 0 || address > 1UL << 30) return Fail("--data-align takes a power of two from 4096 to 1 GiB");
                        Linker.WritableAlign = address;
                    }
                    else if (arg == "--class-align")
                    {
                        // A kernel's classes (--paddr): each on a large page of its own.
                        if (address < Elf.PageSize || (address & (address - 1)) != 0 || address > 1UL << 30) return Fail("--class-align takes a power of two from 4096 to 1 GiB");
                        Linker.ClassAlign = address;
                    }
                    else physicalAddress = address;
                }
            }
            else if (arg == "--flat") flat = true;
            else if (arg == "--closed") closed = true;
            else if (arg == "--relocated-text") relocatedText = true;
            // A line at the end of each phase: its time and the memory it took (LinkTimings).
            else if (arg == "--timings") LinkTimings.Enabled = true;
            else if (arg == "--map" && i + 1 < args.Length) map = args[++i];
            else if (arg == "--shared") shared = true;
            else if (arg == "--no-undefined") noUndefined = true;
            else if (arg == "--no-lto") lto = false;
            else if (arg == "--lto") lto = true;
            else if (arg.StartsWith("-", StringComparison.Ordinal))
                return Fail("unknown link option '" + arg + "'");
            else paths.Add(arg);
        }
        if (output is null || paths.Count == 0)
            return Fail("usage: corlink <file.o> ... -o <output> [--entry symbol] [--flat] [--closed] [--base address] [--paddr address] [--no-lto] [--timings] [--unused-report file]"
                + " [--exports [--keep names]] [--kernel kernel]");
        if (unusedReport is not null && shared) return Fail("--unused-report is for an image with an entry, not a shared object");
        if (exports)
        {
            if (shared || flat || kernelPath is not null || sharedLibraries.Count > 0)
                return Fail("--exports is for a kernel: one image linked whole, with an entry and its symbols");
            if (closed) return Fail("--exports makes the kernel a library, whose modules call into it: it is not --closed");
            if (keepPath is not null && !File.Exists(keepPath)) return Fail("--keep '" + keepPath + "' does not exist");
        }
        else if (keepPath is not null) return Fail("--keep names what a kernel linked with --exports keeps for its modules");
        // WHAT THE BUILD'S MODULES IMPORT, one name a line: roots beside the
        // entry and the public surface (PublicApi), for the runtime's and the
        // library's code those modules call. It never narrows the surface.
        string[]? keep = keepPath is null ? null
            : File.ReadAllLines(keepPath).Select(line => line.Trim()).Where(line => line.Length > 0 && !line.StartsWith('#')).ToArray();
        // WHAT THE MODULES ASSUMED OF THE KERNEL THEY WERE BUILT AGAINST comes
        // in with their imports (KernelAssumptions): a type initialised by
        // the link keeps its state word, and is laid down made whether or not
        // the pruned kernel's own code names it (Preinit.AlsoNamed); a body a
        // module inlined keeps its function, so that this link says the
        // body's name again. The names themselves are no symbols.
        // (Set by every link, never left from the one before in this process.)
        Preinit.AlsoNamed = null;
        Preinit.Folded = null;
        HashSet<string>? assumedBodies = null;
        if (keep is not null)
        {
            assumedBodies = new(StringComparer.Ordinal);
            HashSet<string> taken = assumedBodies;
            HashSet<string> made = new(StringComparer.Ordinal);
            keep = keep.Select(name =>
            {
                if (name.StartsWith(KernelAssumptions.InitPrefix, StringComparison.Ordinal))
                {
                    string word = name[KernelAssumptions.InitPrefix.Length..];
                    made.Add(word);
                    return word;
                }
                int digits = KernelAssumptions.BodyPrefix.Length + KernelAssumptions.BodyDigits + 1;
                if (!name.StartsWith(KernelAssumptions.BodyPrefix, StringComparison.Ordinal) || name.Length <= digits) return name;
                taken.Add(name[digits..]);
                return name[digits..];
            }).Distinct(StringComparer.Ordinal).ToArray();
            Preinit.AlsoNamed = made.Count > 0 ? made : null;
        }
        KernelExports? kernel = null;
        if (kernelPath is not null)
        {
            if (flat || physicalAddress is not null || closed || baseAddress is not null)
                return Fail("--kernel links a module, which is a shared object loaded wherever the kernel puts it");
            try { kernel = KernelExports.Read(kernelPath); }
            catch (ElfFormatException error) { return Fail(error.Message); }
            shared = true;
        }
        if (flat && physicalAddress is not null) return Fail("--paddr is for ELF output; use --base for flat images");
        // A kernel's classes alone are aligned so (Linker.AssignAddresses): a
        // program's, a library's and a flat image's never are.
        if (Linker.ClassAlign != 0 && physicalAddress is null) return Fail("--class-align is for a kernel's image: give it with --paddr");
        // Its classes on the boundary in physical memory too: asked by the
        // link itself (Linker.LinkImage), of the base it settles on -- and
        // here already when --base is given, before any code is made.
        if (Linker.ClassAlign != 0 && baseAddress is { } givenBase && (givenBase - physicalAddress!.Value) % Linker.ClassAlign != 0)
            return Fail($"--class-align 0x{Linker.ClassAlign:x}: the base 0x{givenBase:x} and --paddr 0x{physicalAddress.Value:x} must lie a multiple of it apart, or a class aligned in its addresses is not in physical memory");
        if (closed && (shared || sharedLibraries.Count > 0)) return Fail("--closed is for an image linked against no shared library");
        if ((shared || sharedLibraries.Count > 0) && (flat || physicalAddress is not null))
            return Fail("shared libraries cannot be combined with flat output or a physical address");
        if (!shared && sharedLibraries.Count > 0 && baseAddress is not null)
            return Fail("a dynamically linked executable is laid out at the default address");
        string destination = Path.GetFullPath(output);
        LinkTimings.Start();
        List<(string, ObjectFile)> inputs = new();
        // Each object's bytes hashed as it is read (LinkReceipt): what the image is made of.
        List<string> objectHashes = new();
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<(string Path, string Full)> given = new();
        foreach (string path in paths)
        {
            string full = Path.GetFullPath(path);
            if (full == destination) return Fail("output would overwrite input '" + path + "'");
            if (!seen.Add(full)) return Fail("object supplied twice: '" + path + "'");
            if (!File.Exists(full)) return Fail("object does not exist: '" + path + "'");
            given.Add((path, full));
        }
        // EVERY OBJECT READ AND HASHED ON ITS OWN THREAD, each into its own
        // place, then taken in the order given: what is read of one object
        // depends on that object alone, and the order the link sees them in
        // is the command line's as before.
        // Each thread takes the next object not yet taken, so one large
        // object holds up only its own; a failure is said as the serial read
        // said it, the first object's in order.
        string?[] hashes = new string?[given.Count];
        ObjectFile?[] read = new ObjectFile?[given.Count];
        Exception?[] failed = new Exception?[given.Count];
        int nextObject = -1;
        void ReadSome()
        {
            for (int k; (k = Interlocked.Increment(ref nextObject)) < given.Count;)
            {
                // Read so that each unit's IR stays in its file (ReadObjectFile):
                // a link holds the objects' code and tables, never their IR.
                try
                {
                    // Streamed: an object is IR mostly, never held whole for its hash.
                    using (FileStream bytes = File.OpenRead(given[k].Full)) hashes[k] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                    read[k] = ElfReader.ReadObjectFile(given[k].Full);
                }
                catch (Exception error) { failed[k] = error; }
            }
        }
        Task[] readers = new Task[Math.Max(0, Math.Min(given.Count, Environment.ProcessorCount) - 1)];
        for (int t = 0; t < readers.Length; t++) readers[t] = Task.Run(ReadSome);
        ReadSome();
        Task.WaitAll(readers);
        for (int k = 0; k < given.Count; k++)
        {
            if (failed[k] is ElfFormatException format) return Fail(given[k].Path + ": " + format.Message);
            if (failed[k] is Exception error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            objectHashes.Add(hashes[k]!);
            inputs.Add((given[k].Path, read[k]!));
            // EACH INPUT SAID as it is read (Hino: a line for every file built or linked).
            Console.Error.WriteLine("link input: " + given[k].Path + " (" + new FileInfo(given[k].Full).Length + " bytes)");
        }
        // Resolve every input and relocation before writing the destination.
        // LinkException is rendered by Driver, just as for compile-and-link.
        LinkTimings.Phase("read objects");
        // What the units' archives say alike, held once whoever reads them first (IrArchivePool).
        IrArchivePool archivePool = new();
        foreach ((string _, ObjectFile obj) in inputs) obj.ArchivePool = archivePool;
        TargetContract.Validate(inputs);
        // NO OBJECT COMPILED FOR WINDOWS in the ELF image this command makes,
        // refused with the contracts first read, before any pass runs on it.
        Linker.RefuseWindowsObjects(inputs);
        // A LONG-MODE IMAGE'S PROCESSOR IS A LONG-MODE ONE (X86Cpu.ParseLongMode),
        // its contract SSE2's: --cpu names it as for compile.
        bool longModeImage = inputs.Any(input => TargetContract.IsLongMode(input.Item2));
        X86CodeGenerationContract? selected = cpuArguments.Count == 0 ? null
            : longModeImage ? Lang.X86.X86Cpu.ParseLongMode(cpuArguments).LongModeContract() : Lang.X86.X86Cpu.Parse(cpuArguments).Contract;
        if (selected is not null) X86CodeGenerationContract.ValidateTarget(inputs, selected);
        // NO PROCESSOR NAMED, NONE CHOSEN FOR IT: units made for different
        // ones -- a runtime compiled for the 486 in a 386's kernel -- linked
        // into an image that ran CMPXCHG where the 386 has none, and nothing
        // said so. They agree, or the link is told which processor it is for.
        else if (X86CodeGenerationContract.Disagreeing(inputs) is { } disagreeing)
            return Fail(disagreeing.First + " and " + disagreeing.Second + " were compiled for different processors (" + disagreeing.FirstCpu + ", "
                + disagreeing.SecondCpu + "): name the image's with --cpu");
        ManagedLayoutContract.Validate(inputs);
        // Before the link-time optimiser regenerates any unit: the notes are
        // the units' own, and the IR archive's digest covers them.
        if (unusedReport is not null) UnusedReport.Write(inputs, entry, unusedReport);
        // EVERY INTERRUPT HANDLER, THROUGH EVERY UNIT: what no one unit's
        // compile could follow (InterruptNotes).
        // The facts beside the kernel and the modules linked with
        // (InterruptNotes.ReadBeside): the wait check walks into them.
        List<InterruptNotes.Fact> imported = new();
        List<InterruptNotes.Fact> kernelImported = kernelPath is not null ? InterruptNotes.ReadBeside(kernelPath) : new();
        imported.AddRange(kernelImported);
        foreach (string library in sharedLibraries) imported.AddRange(InterruptNotes.ReadBeside(library));
        List<string> interruptErrors = InterruptNotes.Check(inputs.Select(input => input.Item2), Preinit.Peek(inputs.Select(input => input.Item2), longMode: false)?.FrozenSteps, imported);
        // REFUSED, every path listed (InterruptNotes.EveryAllocation): the
        // kernel's handlers reach no allocation since the wake predicate
        // left WaitQueue.WakeAll (Sched.WakeQueuedIfOver) and the AIC's
        // drain stopped making its messages.
        if (interruptErrors.Count > 0) throw new LinkException(interruptErrors);
        if (Switches.IrqLocksReport) foreach (string line in InterruptNotes.IrqLocksReport(inputs.Select(input => input.Item2))) Console.Error.WriteLine(line);
        // WHERE EVERY UNIT'S FREESTANDING FLOAT CODE RUNS (X87Notes): inside
        // a packed block, its own or every caller's -- the kernel's and the
        // modules' linked with, as their links saw them, beside them.
        bool judges = X87Notes.Judges(inputs.Select(input => input.Item2));
        List<X87Notes.Fact> floatsImported = new();
        List<X87Notes.Fact> kernelFloatsImported = kernelPath is not null ? X87Notes.ReadBeside(kernelPath, judges) : new();
        floatsImported.AddRange(kernelFloatsImported);
        foreach (string library in sharedLibraries) floatsImported.AddRange(X87Notes.ReadBeside(library, judges));
        List<string> floatErrors = X87Notes.Check(inputs.Select(input => input.Item2), floatsImported, new[] { entry });
        if (floatErrors.Count > 0) throw new LinkException(floatErrors);
        // AN IMAGE OTHERS LINK AGAINST says what its units call and take
        // beside it, for their links' checks -- a kernel's and a module's
        // beside the image, in the build, never in what is installed.
        if (exports || kernel is not null) InterruptNotes.WriteBeside(destination, inputs.Select(input => input.Item2));
        // And a shared object's: what links against it calls into it too.
        if (exports || kernel is not null || shared) X87Notes.WriteBeside(destination, inputs.Select(input => input.Item2));
        // WHAT THE IMAGE IS MADE FROM, the checks above made whatever it says
        // (LinkReceipt): where nothing it is made from moved, the image is
        // what this link would write, and is left as it is. Not where a
        // report of the optimiser's own was asked for, which only a link makes.
        string? digest = null;
        if (regionReport is null)
        {
            try { digest = LinkReceipt.Digest(args, objectHashes, inputs.Select(input => input.Item2).ToList(), keepPath, kernel, sharedLibraries, backendPath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ElfFormatException) { digest = null; }
        }
        // Nor where a map was asked for and is not there to leave: linked
        // again, and its receipt written for the next.
        if (digest is not null && (map is null || File.Exists(map)) && LinkReceipt.Current(output, digest))
        {
            Console.Error.WriteLine("link current: " + output + " (" + inputs.Count + " objects; nothing it is made from, nor any name it imports, changed)");
            return 0;
        }
        LinkReceipt.Forget(output);
        // A KERNEL WITH EXPORTS IS NOT CLOSED, whatever its address says:
        // what a module calls, subclasses or stores into is outside it, so
        // nothing the link proves about the whole program holds (closed
        // facts, reachability), and neither does a virtual call reaching only
        // the overrides the image itself holds -- a module's driver overrides
        // the kernel's Driver.Bind. NOR A MODULE: its units' calls reach the
        // kernel's overrides too, and other modules'.
        // THE PUBLIC SURFACE, its own roots (PublicApi): every public method
        // and static out of line and exported, however the kernel's callers
        // inlined it -- the class library's public surface too, as a shared
        // library's is; the rest of the kernel's own pruned to what is
        // reached, and withheld from the table below. AND WHAT ITS GENERIC
        // CODE CALLS (`^`): a module's copy of List<T> for its own struct calls
        // what the kernel's List calls, kept and exported as the public
        // surface is, wherever a unit of the kernel withholds it. What --keep
        // names besides is kept too.
        HashSet<string> offered = new(StringComparer.Ordinal), optional = new(StringComparer.Ordinal), withheld = new(StringComparer.Ordinal), kept = new(StringComparer.Ordinal);
        // A SHARED LIBRARY'S AND A MODULE'S THE SAME (shared): their exports
        // their public surface, the rest withheld from .dynsym (Dyn.Withheld).
        if (exports || shared)
        {
            HashSet<string> reached = new(StringComparer.Ordinal);
            foreach (var input in inputs)
            {
                List<string> on, maybe, off, copies, mine;
                // The split library's (`?`): no root but what a copy of generic
                // code reaches (below), shown where the link kept it.
                try { (on, maybe, off, copies, mine) = PublicApi.Read(input.Item2); }
                catch (ElfFormatException error) { return Fail(input.Item1 + ": " + error.Message); }
                offered.UnionWith(on);
                optional.UnionWith(maybe);
                withheld.UnionWith(off);
                reached.UnionWith(copies);
                kept.UnionWith(mine);
            }
            // Of what the copies reach, what a unit here defines and withholds:
            // shown where kept, as a static is (`~`); the rest is shown already,
            // or another image's.
            // And of the split library's (`?`), what those copies reach: a
            // module's List<T> copy calls it whether the kernel's code does or not.
            reached.IntersectWith(exports ? withheld.Concat(kept) : withheld);
            optional.UnionWith(reached);
            if (exports) keep = (keep ?? Array.Empty<string>()).Concat(offered).Concat(optional).Distinct(StringComparer.Ordinal).ToArray();
        }
        // The native names the units call, read before the link takes their notes.
        HashSet<string> native = NativeLibraries.ReadSymbols(inputs.Select(input => input.Item2));
        // A KERNEL'S SMALL BODIES OFFERED ITS MODULES, taken from the units as
        // compiled; and a module's side of it: the kernel's bodies it may
        // inline, each only where this kernel says its name, and the names
        // its units relied on (KernelAssumptions).
        List<KernelAssumptions.Offer>? offers = exports && lto ? KernelAssumptions.Offered(inputs.Select(input => input.Item2)) : null;
        // WHAT AN OFFERED BODY CALLS IS KEPT AND SHOWN, private or not: an
        // operator's body is its struct's constructor called, and a module's
        // link that inlines the one must find the other -- its body, offered
        // too, or failing that its name to call. No source can name it: the
        // index still says it private. In a kernel's first link, every
        // offer's; in its second, pruned to what the modules import, only
        // those of the bodies they took (--keep's y_body names) -- and what
        // those bodies name besides, kept: a module's code may have folded
        // a name of the body away and import it no longer, and the body is
        // said only while everything it names is exported (Write).
        if (offers is not null)
        {
            IEnumerable<KernelAssumptions.Offer> basis = keepPath is null || assumedBodies is null ? offers : offers.Where(offer => assumedBodies.Contains(offer.Function));
            string[] inner = basis.SelectMany(offer => offer.Record.Calls).Distinct(StringComparer.Ordinal).ToArray();
            optional.UnionWith(inner);
            IEnumerable<string> named = keepPath is null ? Array.Empty<string>()
                : basis.SelectMany(offer => offer.Record.References!).Select(IrArchiveEntry.Named);
            keep = (keep ?? Array.Empty<string>()).Concat(inner).Concat(named).Distinct(StringComparer.Ordinal).ToArray();
        }
        // (Read here and taken out only after the units are made again: a
        // unit's IR archive is checked against its sections as compiled.)
        SortedSet<string> needs = new(ModuleInfo.Peek(inputs, KernelAssumptions.NeedsSection), StringComparer.Ordinal);
        IrArchive? kernelBodies = null;
        if (kernel is not null && lto)
        {
            try { kernelBodies = KernelAssumptions.ReadBodies(kernelPath!); }
            catch (ElfFormatException error) { return Fail(kernelPath + KernelAssumptions.BodiesSuffix + ": " + error.Message); }
            // A KERNEL THAT OFFERS BODIES HAS THEM BESIDE IT: its table names
            // them (y_body$...), and without the file beside it the module
            // took none and inlined nothing of the kernel's, saying nothing.
            if (kernelBodies is null && kernel.Names.FirstOrDefault(name => name.StartsWith(KernelAssumptions.BodyPrefix, StringComparison.Ordinal)) is string promised)
                return Fail($"{kernelPath} offers bodies ({promised} and others) but {kernelPath + KernelAssumptions.BodiesSuffix} is not beside it: link the module against the kernel's link output together with its .bodies");
        }
        int regenerated = IrLinkOptimizer.Run(inputs, () => backend ?? new ProcessUnitBackend(backendPath), lto, importBytes,
            closedImageEntry: (flat || closed || physicalAddress is not null) && !exports ? entry : null, parallelBackends: backend is null, regionReport: regionReport,
            // Only the types the image makes, where nothing outside it makes
            // any: no shared object, no shared library, no exports a module
            // derives from (VirtualTargets.Made).
            madeOnly: !Switches.NoRta && !shared && sharedLibraries.Count == 0 && !exports && kernel is null,
            openTypes: exports || kernel is not null, reachableFrom: keep is not null ? entry : null, keep: keep,
            moduleOfKernel: kernel is not null, kernelBodies: kernelBodies, kernelNames: kernel?.Names, kernelBodiesTaken: needs,
            // What the export table below leaves out: a kernel's own, whose
            // calls are all its units'.
            // (A module's too: what it withholds is its own, every other global
            // the kernel's and the other modules' to call.)
            withheld: exports || kernel is not null ? withheld.Where(name => !offered.Contains(name) && !optional.Contains(name)).ToHashSet(StringComparer.Ordinal) : null);
        // The units' notes and the link's own, bound (KernelAssumptions.Bind); a
        // link that is no module's only drops the notes.
        if (kernel is not null) { if (KernelAssumptions.Bind(inputs, kernel, needs) is string unsaid) return Fail(unsaid); }
        else ModuleInfo.Take(inputs, KernelAssumptions.NeedsSection);
        int folded = LinkTimeOptimizer.Run(inputs, lto);
        // The archives' last reader done: their pool goes, not held through layout.
        foreach ((string _, ObjectFile obj) in inputs) obj.ArchivePool = null;
        LinkTimings.Phase("constant returns and coalescing");
        if (selected is not null) X86CodeGenerationContract.ValidateTarget(inputs, selected);
        // Long mode is read before the notes that say so go.
        bool longMode = inputs.Any(input => TargetContract.IsLongMode(input.Item2));

        // What a module must agree with, read before the contracts go: the
        // kernel's units' native contract (one that claims a thread-block
        // model, not an assembled stub's) and their processor -- that same
        // unit's, never the stub's: the assembled entry, linked first, says
        // the 486, and a Pentium kernel's modules were refused for being
        // built as the kernel was.
        byte[]? kernelAbi = null, kernelCpu = null, firstCpu = null;
        if (exports)
        {
            foreach (var input in inputs)
            {
                byte[]? abi = null, cpu = null;
                foreach (Section section in input.Item2.Sections)
                {
                    if (section.Name == TargetContract.SectionName && section.Size == TargetContract.Size
                        && System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(section.Content().AsSpan(20)) != TargetContract.NoTlsClaim)
                        abi = section.Content();
                    if (section.Name == X86CodeGenerationContract.SectionName) cpu = section.Content();
                }
                firstCpu ??= cpu;
                if (abi is not null && kernelAbi is null) { kernelAbi = abi; kernelCpu = cpu; }
            }
            kernelCpu ??= firstCpu;
            inputs.Add(("the link's identity", KernelExports.LinkIdObject()));
        }
        if (kernel is not null) Linker.AgreeWithKernel(inputs, kernel);
        // These contracts have been consumed by validation, and the layout
        // would pass them over (Linker.ConsumedContract). This command links
        // its objects once, so it takes them out here: their memory goes
        // before the image is laid out.
        // The native ABI contract taken first: a shared link exports it and
        // holds its libraries to it (LibraryContract). (Objects compiled for
        // Windows were refused with the contracts first read, above.)
        byte[]? contract = LibraryContract.Of(inputs);
        foreach (var input in inputs)
            input.Item2.Sections.RemoveAll(section => Linker.ConsumedContract(section.Name)
                || section.Name == UsesNotes.SectionName
                || section.Name == InterruptNotes.SectionName
                || section.Name == X87Notes.SectionName);
        // Every unit's frame table names from one pool (FramePool).
        if (lto) FramePool.Run(inputs);
        LinkTimings.Phase("frame names");
        byte[] image;
        bool streamed = false;
        if (flat)
        {
            Linker.FlatImage linked = Linker.LinkFlat(inputs, entry, baseAddress ?? 0x10000, longMode, map);
            image = linked.Bytes;
            Console.Error.WriteLine($"flat: entry=0x{linked.Entry:x} base=0x{linked.Base:x} bss={linked.BssSize} memory={linked.MemorySize}");
        }
        else if (kernel is not null)
        {
            image = Linker.LinkModule(inputs, output, kernel, sharedLibraries.Distinct(StringComparer.Ordinal).ToList(), relocatedText);
        }
        else if (shared || sharedLibraries.Count > 0)
        {
            HashSet<string> defined = new(inputs.SelectMany(x => x.Item2.Symbols).Where(s => s.IsDefined).Select(s => s.Name), StringComparer.Ordinal);
            HashSet<string> unresolved = new(inputs.SelectMany(x => x.Item2.Symbols).Where(s => !s.IsDefined && !defined.Contains(s.Name)).Select(s => s.Name), StringComparer.Ordinal);
            List<string> needed = sharedLibraries.Distinct(StringComparer.Ordinal).Where(path => ElfReader.ExportsOf(File.ReadAllBytes(path)).Any(unresolved.Contains)).ToList();
            image = shared ? Linker.LinkShared(inputs, Path.GetFileName(output), needed, runpath, baseAddress ?? 0, sharedLibraries, longMode: longMode, contract: contract)
                : Linker.Link(inputs, entry, needed, runpath, libraries: sharedLibraries, longMode: longMode, contract: contract);
        }
        else
        {
            // Straight to the file, a chunk at a time (Linker.LinkTo), the
            // inputs' sections taken rather than copied: nothing links them again.
            Linker.ReleaseSections = true;
            Linker.LinkTo(output, inputs, entry, baseAddress ?? Linker.DefaultLoadAddress, physicalAddress, longMode: longMode);
            image = Array.Empty<byte>();
            streamed = true;
        }
        // EVERY PUBLIC METHOD OF ITS OWN IN A SHARED OBJECT'S .dynsym, as in a
        // kernel's table, or the image is not what its units say.
        if (shared && !streamed)
        {
            HashSet<string> dynamic = new(ElfReader.ExportsOf(image), StringComparer.Ordinal);
            List<string> lost = offered.Where(name => !dynamic.Contains(name)).Order(StringComparer.Ordinal).ToList();
            if (lost.Count > 0)
                return Fail(output + ": public members not in the image to export: " + string.Join(", ", lost.Take(8)) + (lost.Count > 8 ? " and " + (lost.Count - 8) + " more" : ""));
        }
        // AN EXECUTABLE'S IMPORT NO LIBRARY EXPORTS IS A REFUSED LINK, as ld
        // refuses one's undefined reference; a shared object's only with
        // --no-undefined, its imports another image's to answer.
        if ((noUndefined || !shared) && kernel is null && (shared || sharedLibraries.Count > 0))
        {
            // What the image's loader finds: its DT_NEEDED and theirs
            // (Linker.ExportsAtStart). Not a [DllImport]'s name, a C library's
            // or a DLL's: the loader's to find (NativeLibraries.ReadSymbols).
            HashSet<string> provided = Linker.ExportsAtStart(image, sharedLibraries, longMode);
            string[] missing = ElfReader.ImportsOf(image).Where(name => !native.Contains(name) && !provided.Contains(name)).Order(StringComparer.Ordinal).ToArray();
            if (missing.Length != 0) return Fail("unresolved shared-library imports: " + string.Join(", ", missing));
        }
        if (!streamed) File.WriteAllBytes(output, image);
        LinkTimings.Phase("layout and write");
        if (exports)
        {
            // In the kernel's own file, a section nothing loads (KernelExports);
            // then, the file's header final, the identity, in both places.
            // A kernel whose table cannot be made is no kernel: not left behind.
            try
            {
                List<KernelExports.Export> globals = KernelExports.GlobalsOf(output);
                // Withheld: internal and private are the kernel's own. And
                // every public method of its own there (+), or the kernel is
                // not what it says; a static or the library's surface (~)
                // where the link kept it.
                globals.RemoveAll(export => withheld.Contains(export.Name) && !offered.Contains(export.Name) && !optional.Contains(export.Name));
                // And the versions and ways in its arguments' facts made
                // (ArgumentFacts.Made): its own units call them by those names,
                // a module's calls name the function.
                globals.RemoveAll(export => ArgumentFacts.Made(export.Name));
                HashSet<string> exported = new(globals.Select(export => export.Name), StringComparer.Ordinal);
                // WHAT A MODULE MAY ASSUME, SAID AS NAMES (KernelAssumptions):
                // each type whose state word the image holds at "completed"
                // -- its initialiser run by this link -- and each small body
                // offered, written beside the image. At the address of what
                // each is about; nothing reads through them.
                {
                    byte[] written = File.ReadAllBytes(output);
                    Dictionary<string, KernelExports.Export> byName = new(StringComparer.Ordinal);
                    foreach (KernelExports.Export export in globals) byName.TryAdd(export.Name, export);
                    List<KernelExports.Export> said = new();
                    foreach (KernelExports.Export export in globals)
                        if (export.Name.EndsWith(KernelAssumptions.ReadyWord, StringComparison.Ordinal) && KernelExports.LoadedWord(written, export.Value) == 1)
                            said.Add(new KernelExports.Export(KernelAssumptions.InitName(export.Name), export.Value, 0, export.Type));
                    int initialised = said.Count;
                    foreach ((string function, string name) in KernelAssumptions.Write(output, offers ?? new(), exported))
                        said.Add(new KernelExports.Export(name, byName[function].Value, 0, byName[function].Type));
                    globals.AddRange(said);
                    Console.Error.WriteLine($"{output}: says {initialised} types initialised by the link and {said.Count - initialised} bodies a module may inline");
                }
                List<string> lost = offered.Where(name => !exported.Contains(name)).Order(StringComparer.Ordinal).ToList();
                if (lost.Count > 0)
                    throw new ElfFormatException(output + ": public members of the kernel not in the image to export: " + string.Join(", ", lost.Take(8)) + (lost.Count > 8 ? " and " + (lost.Count - 8) + " more" : ""));
                // ONE LAYOUT A TYPE: two of a key's names (LayoutNames) -- two
                // units' differing records of one instantiation, or of any
                // type two units define -- would bind a module built against
                // either. A compiler's fault, refused.
                foreach (IGrouping<string, string> key in globals.Select(e => e.Name).Where(name => LayoutNames.Describe(name) is not null)
                    .GroupBy(LayoutNames.KeyOf, StringComparer.Ordinal).Where(key => key.Count() > 1))
                    throw new ElfFormatException(output + ": units differ on " + LayoutNames.Describe(key.First()) + ": " + string.Join(", ", key));
                byte[] table = KernelExports.Table(globals, kernelAbi, kernelCpu, new byte[KernelExports.LinkIdBytes], longMode);
                KernelExports.AddTo(output, table);
                KernelExports.StampLinkId(output);
                Console.Error.WriteLine($"{output}: {globals.Count} kernel exports, {KernelExports.SectionName} {table.Length} bytes");
            }
            catch
            {
                File.Delete(output);
                throw;
            }
        }
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(output, File.GetUnixFileMode(output)
                | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        Console.Error.WriteLine($"{output}: {inputs.Count} objects, {(streamed ? new FileInfo(output).Length : image.Length)} bytes; LTO calls folded={folded}; IR units regenerated={regenerated}");
        Console.Error.WriteLine("link output: " + output + " (" + new FileInfo(output).Length + " bytes)");
        if (digest is not null) LinkReceipt.Record(output, digest);
        return 0;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine("corlink: " + message);
        return 1;
    }
}
