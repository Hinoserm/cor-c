#nullable enable
using System.Globalization;
using System.Text;
using Corsac.Lang.Ir;
using Corsac.Lang.X86;

namespace Corsac.Lang.Lower;

using Block = Corsac.Lang.Ir.Block;
using AstBlock = Corsac.Lang.Block;

/// <summary>
/// The bound syntax tree becomes IR here, and nothing below this knows what
/// a class, a string or a lambda is.
///
/// Everything the language means is decided in this one place: how an
/// object is laid out, how a virtual call finds its target, what a `foreach`
/// over an array turns into, how an exception unwinds. The old code
/// generator decided all of it too, but decided it in terms of one
/// machine's instructions; this decides it in terms of loads, stores, calls
/// and branches, and a backend for any machine takes it from there.
///
/// One instance per compilation. The entry point is <see cref="Lower"/>.
/// </summary>
public sealed partial class Lowering
{
    // The runtime helpers' labels (RuntimeAbi) spell nuint as Mangle does.
    static Lowering()
    {
        if (Mangle(Type.NUInt) != Corsac.Lang.Lto.RuntimeAbi.Word)
            throw new InvalidOperationException($"RuntimeAbi.Word is {Corsac.Lang.Lto.RuntimeAbi.Word}, but nuint mangles as {Mangle(Type.NUInt)}");
    }

    private readonly BindResult _b;
    private readonly Target _t = Target.Current;
    private readonly Module _m;
    private readonly string _file;
    private readonly bool _library;

    /// <summary>
    /// Whether there is no operating system under the program.
    ///
    /// It changes exactly one thing in what is lowered: the entry stub does
    /// not record the stack it was entered on. On Linux the loader leaves
    /// argc and argv there and Os.Args reads them back; on bare metal
    /// whatever jumped to the image left nothing there to read, and the
    /// store would be a write into a static nobody will ever look at -- but
    /// it would also drag in the symbol and imply a contract that does not
    /// hold. Everything else the stub does -- the static initialisers, the
    /// call to Main, the exit through Runtime.Exit -- is the same, because
    /// the platform file is what makes it different.
    /// </summary>
    public static bool Freestanding { get; set; }

    /// <summary>
    /// THE THREAD OWNS ITS x87 AND MMX STATE: an operating system saves it at
    /// every switch -- Linux, and Windows, whose runtime is otherwise the
    /// bare-metal one (Freestanding). Bare-metal code borrows the state of
    /// whatever it interrupted, and keeps it only inside a packed block. SSE's
    /// is owned too, where the system turns it on (CR4.OSFXSR): Linux
    /// wherever the processor has it; Windows -- not 95, not NT 4 -- where a
    /// --cpu with SSE says so, the one place SSE is chosen for a Windows
    /// image (the SSE variants' gate, PackedFeaturesNeverRun).
    /// </summary>
    public static bool OwnsFpuState => !Freestanding || Windows;

    /// <summary>
    /// A freestanding program that keeps a GS of its own: an operating
    /// system's kernel on a machine with several processors, where "this
    /// thread's block" has to mean the one of the processor asking. The
    /// block is then found the way it is on Linux, at gs:[0], and the
    /// program is answerable for GS naming a descriptor whose base is a
    /// block before its first managed instruction runs.
    /// </summary>
    public static bool TlsGs { get; set; }

    /// <summary>
    /// Sys.Syscall is a call of the kernel's own KernelFiles.Syscall(number,
    /// a, b, c, d, e, f), missing arguments 0, bound by name like any other
    /// kernel symbol (--kernel-syscalls): ring-0 code -- the kernel and its
    /// GUI and NT modules -- has no trap to take for Linux's file calls; the
    /// kernel serves them with a plain function. Numbers as Linux's.
    /// </summary>
    public static bool KernelSyscalls { get; set; }

    /// <summary>
    /// A module's compile: the state words of the types its kernel's link
    /// initialised (KernelExports.Initialised), which TouchType does not
    /// test -- and says so (Module.KernelNeeds). Null in every other compile.
    /// </summary>
    public static HashSet<string>? KernelInitialised { get; set; }

    /// <summary>
    /// The width, 32 or 64, of a system call's registers (--syscall-abi):
    /// SyscallWord is a uint or a ulong by it, and Sys.Syscall is Linux's
    /// i386 interface or its x86-64 one.
    /// </summary>
    public static int SyscallAbi { get; set; } = 32;

    /// <summary>
    /// THE CARD MARK BEFORE A REFERENCE STORE AS WELL AS AFTER IT: the
    /// program's threads can be stopped by its collector at ANY instruction,
    /// not only at a poll or a call. CORSAC's kernel and its modules are: a
    /// processor that owes the collector an answer answers from wherever a
    /// Kick's interrupt found it. With the
    /// mark only after the store, a thread sent there between the two, its
    /// value already in the old object and in no register any more, left the
    /// card unset while a minor cycle took the cards, and the young object
    /// was swept with an old one still holding it. With a mark before too,
    /// the card is set for every store a stop can fall inside: taken before
    /// the store, the value is still in the stopped thread's registers, which
    /// its handshake saved on its stack; taken after it, the old object holds
    /// it and its card was read. The mark after stays, for a cycle that takes
    /// the cards while the thread runs. Set wherever StoreSequences is:
    /// --store-sequences (ring 0's kernel and modules, whose processors
    /// answer their collector from a Kick's interrupt).
    ///
    /// NOW ONLY A FALLBACK. Such an image makes its stores as sequences
    /// (StoreSequences), inside which nothing stops a thread between the
    /// store and its card, and each store made one drops its mark before
    /// (CardMarks.FuseStores). What keeps it is a store the compiler could not
    /// make one, which it says.
    /// </summary>
    public static bool CardMarkBefore { get; set; }

    /// <summary>
    /// THE STORE SEQUENCES: every reference store of an i386 image whose
    /// threads its collector stops at ANY instruction -- CORSAC's kernel and
    /// its modules, whose processors answer the collector's handshake from
    /// wherever a Kick's interrupt finds them -- is made by one of the
    /// image's stubs, which no thread is stopped inside. Its Marking
    /// test, its snapshot barrier, the store and its card mark are one
    /// sequence there: a thread stopped between the test and the store would
    /// answer the snapshot and then store over a reference nobody heard of,
    /// and the concurrent cycle lose it. Lowering emits the stores as it
    /// always has, for every pass to read, and says so in the module's
    /// runtime helpers (RuntimeAbi.RefStore); the last pass makes each one
    /// its sequence (CardMarks.FuseStores); Interlocked's reference
    /// exchanges are sequences of their own from the start
    /// (Sys.ExchangeReference). Set with --store-sequences.
    /// </summary>
    public static bool StoreSequences { get; set; }

    /// <summary>
    /// THE THREAD BLOCK IS A PROCESSOR'S, not a thread's: ring 0's kernel and
    /// its modules (--freestanding with --store-sequences), where a
    /// process's kernel code that parks is resumed on whichever processor
    /// runs it next, with that processor's block. A read of the block before
    /// a call is not the block after it (Gvn).
    /// </summary>
    public static bool ThreadBlockPerProcessor { get; set; }

    /// <summary>
    /// The runtime and the class library are shared objects this program
    /// links rather than source compiled into it.
    ///
    /// One thing changes in what is lowered, and it is in the entry stub:
    /// the collector and the stack-trace walker live in the library and
    /// find their own image by the linker's `__data_start`, `_end` and
    /// `__corsac_frames`. Those symbols describe ONE image each, and the
    /// program's are not the library's, so the program hands its own over
    /// at start -- Runtime.RegisterRoots for the statics the collector must
    /// scan, Runtime.RegisterFrames for the table a trace reads.
    /// </summary>
    public static bool Dynamic { get => Corsac.UnitScope.Current.Dynamic; set => Corsac.UnitScope.Current.Dynamic = value; }

    /// <summary>
    /// This compilation is a shared object. It gets one function nobody
    /// wrote -- <see cref="SharedInitName"/> -- which the loader calls
    /// through DT_INIT before anything uses the library, and which tells the
    /// runtime where this image's statics and frame table are.
    /// </summary>
    public static bool SharedObject { get => Corsac.UnitScope.Current.SharedObject; set => Corsac.UnitScope.Current.SharedObject = value; }

    /// <summary>
    /// The unit is for an image that exports its public surface: a shared
    /// library's (--shared, with its initialiser or without it), a kernel
    /// module's (--kernel, which is --shared), or a kernel's, whose units are
    /// freestanding objects (--freestanding --obj) its link (--exports) puts
    /// together. Not a whole program's, flat or hosted. A Windows DLL of the
    /// class library (--windows --shared) records its surface as an ELF
    /// library does, though its link exports every global today: a CORSAC
    /// library of either format exports its C# public surface
    /// (docs/NATIVE-CALLS.md, "Later: both formats").
    /// </summary>
    public static bool ExportingImage { get; set; }

    /// <summary>What DT_INIT points at in a COR-C# shared object.</summary>
    public const string SharedInitName = Corsac.Lang.Elf.Linker.SharedInitName;

    /// <summary>
    /// Some of the sources given are here for their declarations only (see
    /// TypeDecl.Elsewhere), so this compilation is ONE OF SEVERAL that
    /// share them out.
    ///
    /// It changes what a library roots. A whole library publishes every
    /// method of every type; a part of one publishes every method of the
    /// types written in ITS sources, and reaches a generic instantiation
    /// only if its own code asks for one -- because an instantiation
    /// belongs to whoever wanted it, not to the file the template was
    /// written in, and rooting them all would put `List&lt;FileStream&gt;`
    /// in the collections library and make it depend on the file system's.
    /// </summary>
    public static bool PartOfALibrary { get; set; }

    /// <summary>
    /// String literals named by their text and shared across objects
    /// (InternString): in a compile to an object a link puts together with
    /// others, not position-independent. C# interns a literal process-wide:
    /// `""` made by the library and `""` written in a program are one object,
    /// and per object they were two (725). Shared across the objects of one
    /// link: a shared library exports none of its literals (OwnAndUnbound),
    /// so a program's literal and a library's of the same text are still
    /// two objects.
    /// </summary>
    public static bool SharedLiterals { get => Corsac.UnitScope.Current.SharedLiterals; set => Corsac.UnitScope.Current.SharedLiterals = value; }

    /// <summary>
    /// The name of the entry stub, and whether it has to clear .bss itself.
    /// Both change when an assembled object owns `_start`: the stub becomes
    /// something that object calls, and the .bss clear belongs to whatever
    /// runs before the stack is in .bss -- which is that object. A setting
    /// of the compile's process alone (Driver, --asm-entry): the link's
    /// backend never sees it, and knows the stub by Function.ProgramEntry.
    /// </summary>
    public static string EntryName { get; set; } = "_start";
    public static bool EntryClearsBss { get; set; } = true;
    public static string? StartupObject { get; set; }

    /// <summary>
    /// The runtime's settings this program is built with, each `NAME=VALUE`
    /// (--runtime-knob, a project's RuntimeHostConfigurationOption): what
    /// .NET's Native AOT bakes into its image with ILC's --runtimeknob. The
    /// entry stub hands them to Runtime.UseKnobs; nothing reads them from the
    /// environment.
    /// </summary>
    public static IReadOnlyList<string> RuntimeKnobs { get; set; } = Array.Empty<string>();

    /// <summary>The program's assembly name, the same in every unit of it: what its own types are qualified with in a generic's full name.</summary>
    public static string AssemblyName { get; set; } = "program";

    /// <summary>The system library's source files, full paths: a type declared in one is in System.Private.CoreLib.</summary>
    public static IReadOnlySet<string> SystemSources { get; set; } = new HashSet<string>();

    /// <summary>
    /// Whether a type is the system library's, as .NET's are CoreLib's: the
    /// prelude's, or declared in one of its source files -- not merely in a
    /// library this compile was given (a unit compiled with --lib is the
    /// program's own assembly).
    /// </summary>
    private static bool SystemType(TypeSymbol t)
        => t.Decl is TypeDecl d && (d.SourcePath is string path ? SystemSources.Contains(path) : d.FromLibrary);

    public List<CompileError> Errors { get; } = new();

    /// <summary>Method name to the address-bearing symbol, for `corc syms` and the entry table.</summary>
    public Dictionary<string, string> Entries { get; } = new(StringComparer.Ordinal);

    private Lowering(BindResult bound, string file, bool library)
    {
        _b = bound;
        _file = file;
        _library = library;
        _m = new Module(file) { PreserveExports = library || PartOfALibrary };
    }

    /// <summary>
    /// Lowers a whole bound compilation to a module. Only what the entry (or,
    /// for a library, every method) can reach is emitted: a method nothing
    /// calls costs nothing, and it also cannot fail to compile, which
    /// matters for library source that uses intrinsics this target lacks.
    /// </summary>
    public static Module Lower(BindResult bound, CompilationUnit unit, string file,
                               bool library, List<CompileError> errors,
                               Dictionary<string, string>? entries = null)
    {
        Lowering l = new(bound, file, library);
        // What binding said before lowering: a body bound late, for lowering
        // (BodyWantedLate), says its errors after the binder's were reported,
        // and they are this unit's as much as any.
        int saidBefore = bound.Errors.Count;
        // THE STREAMING COPY AND FILL, in code under an operating system
        // (OwnsFpuState: i386's use the MMX registers, which only such code
        // owns; long mode's a general register, and follow the same rule):
        // the backend calls them for a block of 256 KB and more
        // (Select.SelectMemCopy), and no IR does, so they are lowered and
        // kept as the store sequences' routines are (Module.RuntimeHelpers).
        List<MethodSymbol> streams = new();
        if (OwnsFpuState)
            foreach (string name in new[] { "StreamCopy", "StreamFill" })
                if (l.RuntimeMethod(name, 3) is MethodSymbol stream) { l.Require(stream); streams.Add(stream); }
        l.Run(unit);
        foreach (MethodSymbol stream in streams) l._m.RuntimeHelpers.Add(Label(stream));
        l.FillUnreachedSlots();
        l.SayWhy();
        l._m.InterruptFacts = bound.InterruptFacts;
        l._m.Preinit = l.PreinitNotes();
        // The frees the lifetime passes may add (Escape), by the label they
        // call: declared is enough, the body may be another unit's.
        foreach ((string helper, int arity) in new[] { ("Free", 1), ("FreeField", 2), ("FreeHeld", 1), ("FreeReplaced", 2), ("FreeOwnedReplaced", 2), ("KeepField", 2), ("CardMarkObject", 1), ("ShadeObject", 1), ("FreeOwnedElements", 1), ("FreeArrayElements", 1), ("OwnElements", 1), ("FreeStorageInFrame", 1),
                                                       ("RegionEnter", 2), ("RegionLeave", 1), ("RegionLoop", 3), ("AllocRegion", 3), ("AllocNear", 4), ("RegionCatch", 1),
                                                       ("AllocFast", 2), ("AllocFastSized", 4), ("AllocRegionSized", 4) })
            if (l.RuntimeMethod(helper, arity) is MethodSymbol provided) l._m.RuntimeHelpers.Add(Label(provided));
        if (l.MakesStoreSequences) l._m.RuntimeHelpers.Add(Corsac.Lang.Lto.RuntimeAbi.RefStore);
        errors.AddRange(bound.Errors.Skip(saidBefore));
        errors.AddRange(l.Errors);
        if (entries is not null)
        {
            foreach ((string k, string v) in l.Entries)
            {
                entries[k] = v;
            }
        }
        return l._m;
    }

    private void Error(Node at, string message)
        => Errors.Add(new CompileError(_in, at.Line, at.Col, message));

    /// <summary>The file the method being lowered came from, for diagnostics.</summary>
    private string _in = "";

    /// <summary>
    /// The full path of that file, where one is known (FileScope.Path): _in
    /// is its bare name, which LibraryPath took for one in the working
    /// directory.
    /// </summary>
    private string? _inPath;

    /// <summary>
    /// The file a method is written in, by name and by full path, from ONE
    /// declaration: its own part's where `own` and it has a file (a partial
    /// type's methods are in several), else its type's, else its own -- a
    /// name from one and a path from the other named two files. A part's
    /// path is its scope's (FileScope.Path); one with no scope, which only a
    /// made member can be, has its type's, made from the same file.
    ///
    /// A method with neither has no file: not the last method's, which is
    /// another's. The iterator's members (MachineMembers) keep the pair they
    /// were lowered under then, both name and path, as they always kept the
    /// name.
    /// </summary>
    private static (string Name, string? Path) FileOf(MethodSymbol m, MethodDecl? decl, bool own)
    {
        if (own && decl is { File.Length: > 0 }) return (decl.File, decl.Scope?.Path ?? m.Owner.Decl?.SourcePath);
        if (m.Owner.Decl is { } type) return (type.File, type.SourcePath);
        return (decl?.File ?? "", decl?.Scope?.Path);
    }

    // ---- names ---------------------------------------------------------------

    /// <summary>
    /// The symbol a method is compiled under: THE WHOLE OF WHAT A CALLER
    /// COMPILED AGAINST -- the owner's key, the name, every parameter's type
    /// and its passing, and what it returns -- so overloads and same-named
    /// nested types never collide, and an image built against another's
    /// method binds to it only while it is still that method: a kernel's
    /// module, refused by name when the method it calls now returns another
    /// type (KernelExports). The return comes last, after ReturnMark, which
    /// nothing else in a label holds (Mangle escapes every '_').
    ///
    ///   m_Owner_Name_0_r$V$Void                    void Name()
    ///   m_Owner_Name_2_V$I32_R$T$Key_r$V$String    string Name(int, ref Key)
    ///   m_Owner_Name_0_r$R$V$I32                   ref int Name()
    /// </summary>
    public static string Label(MethodSymbol m) => m.LabelMade ??= MakeLabel(m);

    /// <summary>Where a label's return begins (Label).</summary>
    public const string ReturnMark = "_r$";

    /// <summary>
    /// What begins the label of a method that takes its arguments on the
    /// stack whatever they are ([StackArguments]): not a name of this
    /// language's own calling (`m_`), so the backend that passes those in
    /// registers passes this one's as C does, at its calls and in its body
    /// alike -- the name is all either side has (the x86 backend's
    /// RegisterArgs).
    /// </summary>
    public const string StackArgumentsPrefix = "mc_";

    /// <summary>
    /// Whether the method is marked [StackArguments]: code not of this
    /// language calls it by its address with its arguments pushed, the
    /// caller taking them off (cdecl) -- a C library's start routine for a
    /// thread, machine code the runtime wrote, a kernel's assembly. Nothing
    /// else of the method differs: it is not the way in from C that
    /// [UnmanagedCallersOnly] is, which also brings the thread back from C
    /// and keeps C's registers.
    /// </summary>
    public static bool StackArguments(MethodSymbol m)
        => m.Decl is MemberDecl d && d.Attributes.Any(a => a.Target.Length == 0 && a.Is("StackArguments"));

    private static string MakeLabel(MethodSymbol m)
        => (m.Params.Count == 0
         ? $"m_{Owner(m)}_{m.Name}_0"
         : $"{(StackArguments(m) ? StackArgumentsPrefix : "m_")}{Owner(m)}_{m.Name}_{m.Params.Count}_"
         + string.Join("_", m.Params.Select(p => (p.ByRef ? "R$" : "") + Mangle(p.Type))))
         // A RESULT BY REFERENCE is an address, as a ref parameter is: R$.
         + ReturnMark + (m.RefReturn || m.RefReturnReadOnly ? "R$" : "") + Mangle(m.Returns);

    /// <summary>A label without its return: the owner, name and parameters, which a pass that knows a method by its name and arity reads.</summary>
    public static string Bare(string label)
        => label.LastIndexOf(ReturnMark, StringComparison.Ordinal) is int at and > 0 ? label[..at] : label;

    private static string Owner(MethodSymbol m) => OwnerOf(m.Owner.Key);

    /// <summary>A type's key as a method's label spells its owner.</summary>
    public static string OwnerOf(string key) => key.Replace('.', '$');

    /// <summary>A type's key from a static's symbol's spelling of it (Escaped): every `$` and four hex digits the character.</summary>
    public static string Unescaped(string escaped)
    {
        StringBuilder key = new();
        for (int at = 0; at < escaped.Length; at++)
        {
            if (escaped[at] == '$' && at + 4 < escaped.Length
                && int.TryParse(escaped.AsSpan(at + 1, 4), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out int code))
            {
                key.Append((char)code);
                at += 4;
            }
            else key.Append(escaped[at]);
        }
        return key.ToString();
    }

    /// <summary>An injective structural type encoding using '$' as the escape.</summary>
    public static string Mangle(Type t)
    {
        if (t.IsPointer)
            return "P$" + Mangle(t.Pointee!);
        if (t.IsArray)
            return $"A${t.ArrayRank}$" + Mangle(t.Element!);
        if (t.IsNullableValue)
            return "N$" + Mangle(t.Underlying);
        if (t.Symbol is null && t.ParamName is null)
            return "V$" + t.Prim;
        string key = t.Symbol?.Key ?? t.ParamName!;
        StringBuilder encoded = new(t.Symbol is null ? "G$" : "T$");
        foreach (char c in key)
        {
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9')
                encoded.Append(c);
            else
                encoded.Append('$').Append(((int)c).ToString("x4"));
        }
        return encoded.ToString();
    }

    private static string TypeKey(TypeSymbol t) => t.TypeKeyMade ??= MakeTypeKey(t);

    private static string MakeTypeKey(TypeSymbol t) => Escaped(t.Key);

    /// <summary>A type's key as a symbol may spell it: every character but a letter, a digit or `_` as `$` and its four hex digits.</summary>
    private static string Escaped(string key)
    {
        StringBuilder sb = new();
        foreach (char c in key)
        {
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_')
                sb.Append(c);
            else
                sb.Append('$').Append(((int)c).ToString("x4"));
        }
        return sb.ToString();
    }

    /// <summary>
    /// The symbol of a static field: its own ELF symbol, so a library's
    /// statics are the library's -- and, as a method's label is, the whole of
    /// what a reader compiled against: the owner, the name, and its type
    /// after TypeMark, so a kernel's module reading a static the kernel has
    /// retyped is refused by name.
    /// </summary>
    private static string StaticSymbol(FieldSymbol f) => f.StaticSymbolMade ??= $"s_{TypeKey(f.Owner)}_{f.Name}{TypeMark}{Mangle(f.Type)}";

    /// <summary>Where a static's symbol says its type (StaticSymbol).</summary>
    public const string TypeMark = "_t$";

    /// <summary>
    /// THE PROGRAM'S DECLARATIONS NOTHING LOWERED, for the unused-code report
    /// (Module.Unlowered): a program starts at Main and lowers what its calls
    /// reach, so a method nothing calls and a static nothing touches never
    /// become a function or a data item for the report to find unreached.
    /// Only types this compile owns -- not another unit's, a shared object's,
    /// an instantiation or the class library's -- and of those, every method
    /// with a body not emitted and every static field not laid down. A
    /// generic method is never emitted as itself: it is noted, and counts as
    /// used where a copy of it is reached at the same place in the source.
    /// </summary>
    private void NoteUnlowered()
    {
        foreach (TypeSymbol t in _b.Types.Values)
        {
            if (t.Decl is not TypeDecl declared || SystemCode(t) || declared.Elsewhere || declared.Specialised
                || declared.Canon is not null || declared.File == "<prelude>" || t.Decl.External
                // A closure or state machine nobody wrote: the method it came
                // from is the one judged (UsesCapture.CompilerMade).
                || declared.LocalOnly)
                continue;
            foreach (MethodSymbol m in t.Methods)
            {
                if (m.Decl is not MethodDecl method || method.Body is null || method.LocalCopy || method.File == "<prelude>") continue;
                if (method.OwnedImplementation == false || method.AutoAccessor) continue;
                if (_required.Contains(m)) continue;
                _m.Unlowered.Add((true, Display(m), Corsac.Lang.Metadata.UsesCapture.Where(declared.SourcePath, method.File), method.Line));
            }
            foreach (FieldSymbol f in t.Fields)
            {
                if (!f.Static || _statics.Contains(f) || FieldDeclOf(f) is not MemberDecl field || field.Mods.HasFlag(Mods.Const)) continue;
                _m.Unlowered.Add((false, t.Name + "." + f.Name, Corsac.Lang.Metadata.UsesCapture.Where(declared.SourcePath, field.File), field.Line));
            }
        }
    }

    /// <summary>
    /// The declaration a field came from, for its position (the unused-code
    /// report): the field, or the auto-property whose `<Name>` it is.
    /// </summary>
    private static MemberDecl? FieldDeclOf(FieldSymbol f)
    {
        if (f.Owner.Decl is not TypeDecl declaring) return null;
        string name = f.Name.StartsWith('<') && f.Name.EndsWith('>') ? f.Name[1..^1] : f.Name;
        return declaring.Members.FirstOrDefault(d => d is FieldDecl or PropertyDecl && d.Name == name);
    }

    /// <summary>The word holding a [ThreadStatic] field's number (Runtime.ThreadStaticCell).</summary>
    private static string ThreadStaticIndex(FieldSymbol f) => "ts_" + StaticSymbol(f);

    /// <summary>
    /// THE STORAGE OF A STATIC FIELD OF A WORD-SHAPED INSTANTIATION IS ITS
    /// CANONICAL COPY'S. Every word-shaped instantiation runs the canonical
    /// copy's code -- its StaticInit$ as much as its methods, and a shared
    /// generic method over T reaches `Holder&lt;__canon&gt;` whatever T is --
    /// and that code can only name the canonical copy's statics. Storage of
    /// the instantiation's own was a word nothing ever initialised:
    /// `EmptyArray&lt;string&gt;.Value` read null, and Array.Empty&lt;string&gt;()
    /// handed a null to the compiler's own Target initialiser.
    /// </summary>
    private FieldSymbol SharedStatic(FieldSymbol f)
    {
        if (f.Owner.Decl?.Canon is not string canon
            || !_b.Types.TryGetValue(canon, out TypeSymbol? owner)
            || ReferenceEquals(owner, f.Owner))
        {
            return f;
        }
        return owner.Fields.FirstOrDefault(c => c.Static && c.Name == f.Name) ?? f;
    }

    /// <summary>
    /// Whether a type was written in the class library rather than in the
    /// program. What a shared object may supply in this compilation's place:
    /// see Module.Provided, and tests/language/502_program_shadows_library.cor for the case that makes the
    /// question worth asking.
    /// </summary>
    private static bool IsLibrary(TypeSymbol? t) => t?.Decl?.FromLibrary ?? false;

    /// <summary>Whether a source file, by full path, is in the system library's trees (stdlib, runtime).</summary>
    public static Func<string, bool> LibraryPath { get; set; } = _ => false;

    /// <summary>
    /// Whether a type is written in the system library's own sources
    /// (Function.SystemCode): any file of its trees, not only those linked
    /// by default -- a kernel compiles more of them by name.
    /// </summary>
    private static bool SystemCode(TypeSymbol? t)
        => t?.Decl is TypeDecl d && (d.SourcePath is string path ? LibraryPath(path) : d.FromLibrary);

    /// <summary>
    /// A routine written in the system library's sources (Function.
    /// SystemCode): its type's, or the file being lowered -- a method of a
    /// type whose declaration carries no path of its own, as the
    /// freestanding library's types compiled by name do, is its file's.
    /// </summary>
    private bool SystemCodeHere(TypeSymbol? t)
        // A TYPE WITH NO PATH OF ITS OWN -- a lambda's closure, made where its
        // lambda is -- is its file's alone: its declaration's FromLibrary is
        // the compiler's making, and took a program's lambda for the library's.
        => t?.Decl is { SourcePath: null } && _inPath is { } path ? LibraryPath(path) : SystemCode(t) || _inPath is { } own && LibraryPath(own);

    /// <summary>The full path of the file a type is declared in (Function.SourcePath).</summary>
    private static string? SourcePathOf(TypeSymbol? t) => t?.Decl?.SourcePath;

    /// <summary>
    /// THE FILE A MEMBER IS WRITTEN IN, its type's where it says none: a
    /// partial type's member is its own part's -- the library split with a
    /// kernel's modules owns members by their files (Module.OwnsLibraryCode),
    /// and Math, whose first part is the prelude's, gave every member of
    /// Core.cor's part no file of Core.cor's.
    /// </summary>
    private static string? SourcePathOf(MethodSymbol m) => m.Decl is MemberDecl { Scope.Path: string own } ? own : SourcePathOf(m.Owner);

    /// <summary>A static's file, as a method's (SourcePathOf(MethodSymbol)).</summary>
    private static string? SourcePathOf(FieldSymbol f) => FieldDeclOf(f) is { Scope.Path: string own } ? own : SourcePathOf(f.Owner);

    /// <summary>object's descriptor, the declaring type of a call to one of object's own virtuals.</summary>
    internal const string ObjectDispatch = "t_object";

    /// <summary>
    /// Whether the method says `[MethodImpl(MethodImplOptions.NoInlining)]`:
    /// by the flag's name, alone or among others, or by a number with its bit
    /// (8) set.
    /// </summary>
    private static bool NoInlining(MethodDecl decl)
    {
        foreach (AttributeRef a in decl.Attributes)
        {
            if (a.Target.Length != 0 || a.Name is not ("MethodImpl" or "MethodImplAttribute")) continue;
            foreach (AttributeArgument argument in a.Arguments)
            {
                foreach (string word in argument.Words)
                {
                    if (word == "NoInlining") return true;
                    bool hex = word.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
                    if (long.TryParse(hex ? word[2..] : word, hex ? NumberStyles.HexNumber : NumberStyles.Integer,
                                      CultureInfo.InvariantCulture, out long value) && (value & 8) != 0)
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    /// <summary>
    /// What a method is CALLED in a stack trace: `Type.Method`, the way it was
    /// written, rather than the mangled label the linker knows it by. A
    /// constructor is spelled the way .NET spells one.
    /// </summary>
    /// <summary>
    /// A method as a .NET stack trace names it: `Program.Scale(Int32 by,
    /// String[] names)`, `Point..ctor(Double x)`, parameters by their
    /// runtime type's short name, `&amp;` after one passed by reference.
    /// </summary>
    private static string Display(MethodSymbol m)
        => (m.IsCtor ? $"{m.Owner.Name}..ctor" : $"{m.Owner.Name}.{m.Name}")
         + "(" + string.Join(", ", m.Params.Select(p => FrameTypeName(p.Type) + (p.ByRef ? "&" : "") + " " + p.Name)) + ")";

    /// <summary>A parameter's type as a .NET frame writes it: Int32, String, List`1, Int32[], Nullable`1.</summary>
    private static string FrameTypeName(Type t)
    {
        if (t.IsArray && t.Element is Type element) return FrameTypeName(element) + string.Concat(Enumerable.Repeat("[]", t.ArrayRank));
        if (t.IsNullableValue) return "Nullable`1";
        if (t.IsPointer) return FrameTypeName(t.Pointee ?? Type.Void) + "*";
        if (t.Symbol is TypeSymbol named)
        {
            string name = named.Decl is { Template: string template, TemplateArgs.Count: > 0 } made
                ? template + "`" + made.TemplateArgs.Count : named.Name;
            int dot = name.LastIndexOf('.');
            return dot < 0 ? name : name[(dot + 1)..];
        }
        if (t.ParamName is string generic) return generic;
        string full = RuntimeName(t);
        return full.StartsWith("System.", StringComparison.Ordinal) ? full["System.".Length..] : full;
    }

    // ---- the thread block ------------------------------------------------------
    //
    // Everything the runtime needs ONE OF PER THREAD lives in a block of words
    // this compiler and runtime/src/core/runtime.cor (class Tls) both know the shape of.
    // The handler chain head and the entry stack pointer used to be single
    // words of .bss, which is exactly one of each for the whole process: two
    // threads inside `try` interleaved one list, and the collector scanned one
    // thread's stack.
    //
    // On Linux the block is reached through GS -- its address is the base of a
    // GDT entry set with set_thread_area(2), and its first word is its own
    // address, glibc's convention -- so `mov eax, gs:[0]` answers it. With no
    // operating system there is one thread and no GDT worth the trouble, so
    // the address sits in a word of .bss instead and the entry stub fills it
    // in; a freestanding program needs no GS and no set-up call.
    //
    // The offsets are byte offsets into the block, scaled by the word size the
    // same way the handler record's are, so the layout is the same shape on a
    // 64-bit target. KEEP IN STEP WITH class Tls IN runtime/src/core/runtime.cor.

    /// <summary>The main thread's block: .bss, so it needs no allocator.</summary>
    public const string ThreadBlock0 = "__corsac_tls0";

    /// <summary>Where the block's address is when there is no GS to keep it in.</summary>
    public const string ThreadBlockSelf = "__corsac_tls_self";

    public const int TlsSelf = 0;
    public const int TlsHandler = 4;
    public const int TlsStackBase = 8;
    public const int TlsStackLimit = 12;
    public const int TlsAllocPtr = 16;
    public const int TlsAllocLimit = 20;
    public const int TlsThreadId = 24;
    public const int TlsState = 28;
    /// <summary>This thread's [ThreadStatic] cells: an object?[] (Tls.ThreadStatics).</summary>
    public const int TlsThreadStatics = 168;
    /// <summary>The block's size on i386, runtime Tls.Bytes: its 59 slots
    /// times four. The floor of ThreadBlockBytes, which takes the runtime's
    /// own constant where the runtime is compiled.</summary>
    public const int TlsBytes = 236;

    /// <summary>THE SIZE OF ThreadBlock0, the block of a thread no platform
    /// gives one: in the compilation of the runtime (`runtime`, its Runtime
    /// type), that runtime's Tls.Bytes as bound for this target, so that a
    /// slot added there needs no change here -- by hand the two drifted
    /// once, and the last slot was read past the block. A runtime that
    /// declares no Tls, or whose Tls has no Bytes bound, is refused rather
    /// than given the floor, the very
    /// drift this is for; a program with no runtime has the floor, TlsBytes
    /// scaled by the word, whatever types of its own it names Tls.</summary>
    int ThreadBlockBytes(TypeSymbol? runtime)
    {
        int bytes = TlsBytes / 4 * _t.WordSize;
        if (runtime is null) return bytes;
        // Named where the runtime declares it, not where lowering stopped (a
        // Runtime with no declaration, which nothing makes, counts as owned
        // and is named by the last file lowered).
        string file = runtime.Decl?.File ?? _in;
        if (!_b.Types.TryGetValue("Tls", out TypeSymbol? tls))
        {
            Errors.Add(new CompileError(file, 0, 0,
                $"the runtime declares no Tls, whose Bytes sizes the main thread's block: the unit that owns {RuntimeType} must hold Tls"));
            return bytes;
        }
        file = tls.Decl?.File ?? file;
        bool isBound = _b.Constants.TryGetValue((tls, "Bytes"), out long bound);
        if (!isBound || bound < bytes || bound >= 1 << 16)
        {
            Errors.Add(new CompileError(file, 0, 0,
                $"the runtime's Tls.Bytes ({(isBound ? bound.ToString() : "not bound")}) cannot size the main thread's block: at least {bytes} bytes, under 64 KiB"));
            return bytes;
        }
        return (int)bound;
    }

    /// <summary>
    /// THE RUNTIME'S METADATA CONSTANTS (gc.cor's Meta) CHECKED AGAINST THE
    /// LAYOUT THIS COMPILER WRITES (DescriptorLayout), where the runtime is
    /// compiled: its head, header start, inline display, mark and header
    /// word numbers, and its slot width as this compile's encoding has it
    /// (--absolute-slots). A drift is every type test and every collection
    /// reading the wrong words, refused here instead.
    /// </summary>
    void CheckMetaLayout(TypeSymbol runtime)
    {
        string file = runtime.Decl?.File ?? _in;
        if (!_b.Types.TryGetValue("Meta", out TypeSymbol? meta))
        {
            Errors.Add(new CompileError(file, 0, 0, $"the runtime declares no Meta, its reader of the metadata's layout (DescriptorLayout): the unit that owns {RuntimeType} must hold Meta"));
            return;
        }
        file = meta.Decl?.File ?? file;
        (string Name, long Value)[] wanted =
        {
            ("HeadBytes", DescriptorLayout.HeadBytes), ("HeaderStart", DescriptorLayout.HeaderStart),
            ("InlineDisplay", DescriptorLayout.InlineDisplay), ("MarkValue", DescriptorLayout.MarkValue),
            ("WordBytes", DescriptorLayout.WordBytes), ("EntriesAt", DescriptorLayout.DeepEntriesAt),
            ("NameWord", DescriptorLayout.Name), ("SizeWord", DescriptorLayout.Size), ("DepthWord", DescriptorLayout.Depth),
            ("DeepDisplayWord", DescriptorLayout.DeepDisplay), ("InterfacesWord", DescriptorLayout.Interfaces), ("MarkWord", DescriptorLayout.Mark),
            ("FlagsWord", DescriptorLayout.Flags), ("PayloadWord", DescriptorLayout.Payload), ("RefMapWord", DescriptorLayout.RefMap),
            ("GcFlagsWord", DescriptorLayout.GcFlags), ("ElementWord", DescriptorLayout.Element), ("OwnedMapWord", DescriptorLayout.OwnedMap),
            ("ShapeWord", DescriptorLayout.Shape), ("TypeContextWord", DescriptorLayout.TypeContext), ("VarianceWord", DescriptorLayout.Variance),
            ("SlotBytes", SlotBytes),
        };
        foreach ((string name, long value) in wanted)
            if (!_b.Constants.TryGetValue((meta, name), out long bound) || bound != value)
                Errors.Add(new CompileError(file, 0, 0, $"the runtime's Meta.{name} ({(_b.Constants.ContainsKey((meta, name)) ? bound.ToString() : "not bound")}) is not the metadata layout's {value} (DescriptorLayout)"));
    }

    /// <summary>The type the runtime library provides its hooks in.</summary>
    public const string RuntimeType = "Runtime";

    // ---- the module ------------------------------------------------------------

    private readonly Dictionary<string, string> _strings = new(StringComparer.Ordinal);
    private readonly Dictionary<TypeSymbol, string> _descriptors = new();
    private readonly Dictionary<TypeSymbol, string> _interfaceDescriptors = new();
    private readonly Dictionary<string, string> _sequenceDescriptors = new(StringComparer.Ordinal);
    private readonly HashSet<FieldSymbol> _statics = new();
    private readonly HashSet<MethodSymbol> _required = new();
    private readonly Queue<MethodSymbol> _work = new();

    private void Run(CompilationUnit unit)
    {
        MethodSymbol? entry = null;

        // NOT A TYPE WHOSE MEMBERS WERE NEVER ASKED FOR, here and in the walks
        // over every type below: a word-shaped specialisation, whose methods
        // are its canonical copy's and are emitted, rooted and initialised as
        // that copy's (Emits, Canonical), and which asking would declare
        // (TypeSymbol.EnsureMembers) to find nothing of its own. Or a copy
        // made per argument that nothing in the unit used: no Main, no
        // static and no virtual of it is reached, and none is rooted -- not
        // even, in a unit with no entry, its statics, which only a call
        // nothing made could reach. A whole library defers none (Monomorphiser.
        // BodiesLater), and roots every one as it always did; a part of one
        // roots no copy, and defers them as a program does.
        foreach (TypeSymbol t in _b.Types.Values)
        {
            if (t.MembersPending) continue;
            // By name (MemberWatch): a type that has no Main says nothing else here.
            foreach (MethodSymbol m in t.FindMethods("Main"))
            {
                if (ReferenceEquals(m.Owner, t) && m.Static && Emits(m) && (StartupObject is null || TypeDecl.Unaside(t.Key) == StartupObject))
                {
                    entry = m;
                }
            }
        }

        // A DLL IS ENTERED AT DllMain AND AT ITS EXPORTS (Lowering.Windows),
        // never at a Main it may also have.
        List<MethodSymbol>? exports = Dll && !_library ? RootExports() : null;
        if (exports is not null)
        {
            EmitDllEntry(exports);
        }
        // THE RUNTIME DLL (--windows --shared): a DllMain that starts the
        // runtime, and no export of its own choosing -- the link exports
        // every global.
        else if (Dll && _library && Windows)
        {
            EmitDllEntry(new List<MethodSymbol>());
        }
        if ((entry is not null || exports is not null) && !_library)
        {
            if (exports is null)
            {
                _m.Main = CallLabel(entry!);
                if (Windows) EmitWindowsEntry(entry!);
                else EmitEntry(entry!);
            }
            // The frees the lifetime passes may call (Escape) have bodies in
            // the program: the passes run after lowering, and a call they add
            // to a routine nothing else reached would name a symbol no one
            // defines.
            foreach ((string helper, int arity) in new[] { ("Free", 1), ("FreeReplaced", 2), ("FreeOwnedReplaced", 2), ("FreeOwnedElements", 1), ("FreeArrayElements", 1), ("OwnElements", 1), ("FreeStorageInFrame", 1),
                                                           ("RegionEnter", 2), ("RegionLeave", 1), ("RegionLoop", 3), ("AllocRegion", 3), ("AllocNear", 4), ("RegionCatch", 1),
                                                           // The allocation put in place last (AllocatorFastPaths).
                                                           ("AllocFast", 2), ("AllocFastSized", 4), ("AllocRegionSized", 4),
                                                           // What a field site becomes when the link defines it
                                                           // (IrLinkOptimizer.DefineFieldSites): without their bodies here
                                                           // a program compiled to an object and linked on its own
                                                           // stopped with "Field sites need Runtime.KeepField".
                                                           ("FreeField", 2), ("KeepField", 2),
                                                           // The safepoint a loop's back edge calls, written by the
                                                           // backend (BackEdgePolls); the inliner keeps it only where
                                                           // the collector stays.
                                                           ("Poll", 0) })
                if (RuntimeMethod(helper, arity) is MethodSymbol provided) Require(provided);
        }

        if (SharedObject)
        {
            EmitSharedInit();
        }
        ModuleInitializers();

        // Roots: a library publishes everything; a program starts at Main.
        if (_library || PartOfALibrary || entry is null && exports is null)
        {
            // A COPY OF THE TABLE: a descriptor made here can declare a type's
            // members on first use, whose signatures may make a tuple shape
            // -- a new entry in the table (TypeSymbol.EnsureMembers).
            foreach (TypeSymbol t in _b.Types.Values.ToList())
            {
                // A PRELUDE TYPE THE LIBRARY ADDS TO. `Math` is the prelude's,
                // for its intrinsics, and Core.cor gives it Abs(long) and
                // Min(long, long) with bodies: those are the library's to
                // publish, or every other library calling them links against
                // a symbol nobody defines. Emits skips the intrinsics.
                if (t.Decl?.File == "<prelude>")
                {
                    // One part of a split library roots only its own file's.
                    foreach (MethodSymbol m in t.Methods)
                        if (_library || (PartOfALibrary && m.Decl?.OwnedImplementation == true)) Require(m);
                    continue;
                }
                if (t.Decl?.FromLibrary == true && !_library) continue;
                if (t.MembersPending) continue;
                // Another shared object's; and, when this is one library of
                // several, an instantiation is reached rather than rooted --
                // a tuple's shape too, which its declaration does not call one:
                // one only another library's signature named, (BigInteger,
                // BigInteger), rooted here had the runtime's library call that
                // library's BigInteger.ToString, a name from above.
                // Quietly (MemberWatch): a watched type is no partial one, and no
                // member of it is ever this unit's to root.
                if ((t.Decl?.Elsewhere == true && t.Decl.Watch is null && !t.Methods.Any(method => method.Decl?.OwnedImplementation == true))
                    || t.Decl?.Watch is not null
                    || (PartOfALibrary && (t.Decl?.Specialised == true || IsTupleShape(t))))
                {
                    continue;
                }
                foreach (MethodSymbol m in t.Methods.Where(m => _library || PartOfALibrary || m.Static))
                {
                    // A GENERIC METHOD'S COPY (MemberDecl.LocalCopy) is an
                    // instantiation too, reached rather than rooted in one
                    // library of several: Array.Empty<PointF>, made because
                    // another library's declaration named it, rooted here had
                    // the runtime's library make a PointF[] -- and call
                    // PointF's members, names from above. A consumer makes
                    // its own copy, as it always has.
                    if (PartOfALibrary && m.Decl is MemberDecl { LocalCopy: true }) continue;
                    Require(m);
                }
                if ((_library || PartOfALibrary) && t.Decl?.Elsewhere != true)
                    foreach (FieldSymbol field in t.Fields.Where(field => field.Static)) _statics.Add(field);

                // A TYPE'S IDENTITY IS ITS DESCRIPTOR'S ADDRESS, and the
                // image that declares the type owns it -- whether or not
                // that image's own code ever makes one. Without this,
                // `throw new IOException(...)` in a library above found no
                // descriptor anywhere: the runtime declares IOException and
                // never throws one, and every library above declares it
                // `--ref` and may not emit a second.
                // ONE IMAGE'S, as its statics are: of a type in parts across
                // units, the unit whose part comes first (Elsewhere: the
                // first is another unit's), or two units of one link both
                // defined t_Os.
                // NOT A TUPLE'S SHAPE: an instantiation, whoever makes one owns it.
                if ((_library || PartOfALibrary) && t.Decl is { Canon: null, Specialised: false, Elsewhere: false } && t.Decl.TypeParams.Count == 0 && !IsTupleShape(t))
                {
                    if (t.Kind == TypeKind.Interface)
                    {
                        InterfaceDescriptor(t);
                    }
                    else if (t.Kind is TypeKind.Class or TypeKind.Struct)
                    {
                        ClassDescriptor(t);
                    }
                }
            }
        }

        DrainWork();
        _workDrained = true;
        NoteUnlowered();

        TypeSymbol? runtimeOwner = _b.Types.Values.FirstOrDefault(t => t.Name == RuntimeType);
        bool ownsRuntime = runtimeOwner is not null && runtimeOwner.Decl?.Elsewhere != true;
        if (ownsRuntime || (!_library && runtimeOwner is null))
        {
            // The main thread's block, and the word that finds it where there
            // is no GS. Ordinary library objects reference this storage;
            // only the entry/runtime-owning compilation defines it.
            // THE RUNTIME'S, not the program's: with a shared runtime there
            // is one thread block for the process and it is the library's,
            // and a program carrying a second one would have a handler chain
            // and an allocation buffer nothing else could see.
            _m.Data.Add(new DataItem(ThreadBlock0, new byte[ThreadBlockBytes(ownsRuntime ? runtimeOwner : null)]) { Zero = true, Align = _t.WordSize, FromLibrary = true });
            if (ownsRuntime) CheckMetaLayout(runtimeOwner!);
            _m.Data.Add(new DataItem(ThreadBlockSelf, new byte[_t.WordSize]) { Zero = true, Align = _t.WordSize, FromLibrary = true });
            // Windows: the TLS slot's number, which every read of the block
            // names (Selector.TlsBaseSymbol) and the runtime fills from TlsAlloc.
            if (Windows)
            {
                _m.Data.Add(new DataItem(Corsac.Lang.X86.Selector.TlsBaseSymbol, new byte[_t.WordSize]) { Zero = true, Align = _t.WordSize, FromLibrary = true });
                _m.Data.Add(new DataItem(Corsac.Lang.X86.Selector.TlsOffsetSymbol, new byte[_t.WordSize]) { Zero = true, Align = _t.WordSize, FromLibrary = true });
            }
        }

        // STATICS MADE WHILE THE STATICS ARE LAID DOWN, laid down in turn: a
        // table laid down as data (StaticArrayData) may be the first of its
        // array type the unit names, and its descriptor builds the sequence
        // interfaces' routines then (ArrayFaces) -- one storing a reference
        // marks a card, and the card table's static was new to a unit of
        // tables alone, added to the set being walked.
        // AND WHAT THEY REQUIRE, LOWERED IN TURN: such a descriptor's routines
        // call the library (ArrayFaces' Runtime.ArrayFaceWidenedReal), required here
        // after the methods were drained -- a call to a label no body was
        // made for, and the link refused the program (1963). Each round of
        // statics is followed by lowering what it required, and what that
        // adds to the statics is the next round's.
        HashSet<FieldSymbol> laid = new();
        // And an enum box's array, once Enum.GetValues(Type) is required
        // (SettleEnumArrays): a round more for what that descriptor requires.
        for (List<FieldSymbol> next = _statics.ToList(); next.Count > 0 || _work.Count > 0 || SettleEnumArrays(); next = _statics.Where(f => !laid.Contains(f)).ToList())
        {
        if (next.Count == 0)
        {
            _workDrained = false;
            DrainWork();
            _workDrained = true;
            continue;
        }
        foreach (FieldSymbol f in next)
        {
            laid.Add(f);
            // A candidate the link was told of (Lto.Preinit): the link's
            // storage, a word it lays the object in or leaves empty.
            if (_preinitNoted.Contains(f)) continue;
            // Another shared object's static, reached by its symbol.
            if (f.Owner.Decl?.Elsewhere == true)
            {
                continue;
            }
            // A struct of numbers is the bytes of its own, held in line (StaticHeldInline).
            bool heldInline = StaticHeldInline(f);
            int size = heldInline ? Math.Max(1, StructOf(f.Type).InstanceSize) : Math.Max(1, f.Type.Size);
            // A [ThreadStatic]'s storage is each thread's cell; the image keeps
            // its number among the program's thread statics, 0 until its first
            // touch gives it one.
            if (f.ThreadStatic)
            {
                _m.Data.Add(new DataItem(ThreadStaticIndex(f), new byte[_t.WordSize])
                {
                    Zero = true, Align = _t.WordSize, FromLibrary = IsLibrary(f.Owner), SystemCode = SystemCode(f.Owner), SourcePath = SourcePathOf(f),
                    Coalescible = f.Owner.Decl?.Specialised == true,
                    SourceFile = FieldDeclOf(f)?.File, Line = FieldDeclOf(f)?.Line ?? 0, Display = f.Owner.Name + "." + f.Name,
                });
                continue;
            }
            if (StaticArrayData(f) is string table)
            {
                // The field's word and the table it names: the table's elements are written as any array's are.
                NoteStatic(StaticSymbol(f), f, ReadOnlyStatic(f));
                NoteStatic(table, f, readOnly: false);
                // A `static readonly` table's field is never written again, so
                // its word is read-only data and every load of it folds to the
                // table's address (ReadOnlyFold). Unless the type has a static
                // constructor: C# lets that assign a readonly static even when
                // it has an initialiser, and the word must stay writable.
                bool fixedField = f.Owner.Decl is TypeDecl declaring
                    && declaring.Members.OfType<FieldDecl>().Any(d => d.Name == f.Name && d.Mods.HasFlag(Mods.Readonly))
                    && !declaring.Members.OfType<MethodDecl>().Any(m => (m.IsCtor && m.Mods.HasFlag(Mods.Static))
                                                                     || m.Name == "StaticConstructorBody$");
                DataItem holder = new(StaticSymbol(f), new byte[size])
                {
                    Align = AlignFor(size, _t.Align64), FromLibrary = IsLibrary(f.Owner), SystemCode = SystemCode(f.Owner), SourcePath = SourcePathOf(f), ReadOnly = fixedField,
                    Coalescible = f.Owner.Decl?.Specialised == true,
                    SourceFile = FieldDeclOf(f)?.File, Line = FieldDeclOf(f)?.Line ?? 0, Display = f.Owner.Name + "." + f.Name,
                };
                holder.Relocs.Add(new DataReloc(0, table, 0));
                _m.Data.Add(holder);
                continue;
            }
            if (StaticConstantData(f, size)) continue;
            NoteStatic(StaticSymbol(f), f, ReadOnlyStatic(f));
            _m.Data.Add(new DataItem(StaticSymbol(f), new byte[size])
            {
                Zero = true, Align = heldInline ? Math.Max(1, StructOf(f.Type).InlineAlign) : AlignFor(size, _t.Align64), FromLibrary = IsLibrary(f.Owner), SystemCode = SystemCode(f.Owner), SourcePath = SourcePathOf(f),
                Coalescible = f.Owner.Decl?.Specialised == true, Volatile = f.Volatile,
                SourceFile = FieldDeclOf(f)?.File, Line = FieldDeclOf(f)?.Line ?? 0, Display = f.Owner.Name + "." + f.Name,
            });
        }
        }
        // THE UNIT'S PUBLIC SURFACE, once everything it defines is known: a
        // kernel's and a shared library's alike.
        RecordPublicApi();
        if (ExportingImage) RecordReached();
        _m.ExportsSurface = ExportingImage;
    }

    /// <summary>
    /// Lowers every method required and not yet lowered, and what each of
    /// them requires in turn, until nothing is left (Run, and the rounds of
    /// statics after it).
    /// </summary>
    private void DrainWork()
    {
        while (_work.Count > 0)
        {
            SealFunctions();
            MethodSymbol m = _work.Dequeue();

            if (m.Decl is null && m.Owner.Kind == TypeKind.Struct && IsTupleShape(m.Owner))
            {
                if (ConcreteShape(m.Owner)) EmitTupleMethod(m);
                continue;
            }

            if (m.Decl?.Body is null)
            {
                continue;       // abstract, external, or an intrinsic
            }

            // A COPY'S METHOD NOTHING BOUND TO BEFORE: its body was left
            // unchecked until used (Binder.WantBody), and is checked now.
            _b.BodyWantedLate?.Invoke(m);
            EmitMethod(m, m.Decl);
            // AND ITS COPY THAT RUNS INSIDE ITS CALLER'S STATE (CopiesInside):
            // what a kept state's calls call, keeping none of its own.
            if (CopiesInside(m))
            {
                _insideCopy = true;
                try { EmitMethod(m, m.Decl); }
                finally { _insideCopy = false; }
            }
            // Its syntax and what the binder said of it, now that nothing
            // will read them again (Lowering.Release).
            if (m.Decl is MethodDecl lowered) ReleaseBody(m, lowered);
        }
        SealFunctions();
    }

    /// <summary>
    /// NO ARGUMENTS, LAID DOWN IN DATA: a freestanding Main taking them runs
    /// before anything has given the runtime a heap (Platform.SetHeap), and
    /// the empty array made for it in the entry stopped the image with "no
    /// heap" before Main's first line. One array object of no elements, as
    /// the heap would hold it, which nothing can write and nothing frees
    /// (StaticArrayData).
    /// </summary>
    private string EmptyArgs(Type element)
    {
        int stride = ElementStride(element);
        int w = _t.WordSize;
        byte[] block = new byte[(_t.ArrayHeaderBytes + w + w - 1) / w * w];
        WriteWord(block, _t.ArrayCountOffset, 0);
        const string sym = "sa_entry_args";
        // ONCE AN OBJECT: the C library's main and the entry each run Main's
        // call (EmitRunMain), and a second item of the name was a duplicate
        // symbol the writer refused.
        if (_m.Data.Any(d => d.Name == sym)) return sym;
        DataItem item = new(sym, block) { Align = _t.Align64, Exported = false, NoReferences = true };
        item.Relocs.Add(new DataReloc(0, SequenceDescriptor(ElementKey(element), stride, isString: false, elementType: element), _t.DescriptorBytes));
        _m.Data.Add(item);
        return sym;
    }

    /// <summary>
    /// A STATIC ARRAY OF CONSTANTS AS DATA (FieldDecl.StaticData): the array
    /// object laid down exactly as the heap would hold it -- the vtable of its
    /// sequence descriptor, the count, the elements -- in the writable data
    /// section, since a C# array may be written. Answers its symbol, or null
    /// when the field is not one. The collector never frees it: it is not in
    /// the heap, and a pointer outside the heap is no block (Gc.BlockForPointer);
    /// the data section is read as roots, so what a program stores into a
    /// string table later is kept.
    /// </summary>
    private string? StaticArrayData(FieldSymbol f)
    {
        if (f.Owner.Decl is not TypeDecl owner
            || owner.Members.OfType<FieldDecl>().FirstOrDefault(d => d.Name == f.Name && d.StaticData is not null) is not { StaticData: { } table }
            || f.Type.Element is not Type element || InlineElement(element) && !table.Zeroed)
        {
            return null;
        }
        int w = _t.WordSize;
        // A ZEROED ARRAY (Binder.ZeroedArrayOf) of any element, at the stride
        // a `new` makes it at; a table's of a keyword type.
        int stride = table.Zeroed ? ElementStride(element) : Math.Max(1, element.Size);
        int count = table.Count;
        int bytes = _t.ArrayHeaderBytes + stride * count;
        bytes = (bytes + w - 1) / w * w;
        byte[] block = new byte[Math.Max(bytes, _t.ArrayHeaderBytes + w)];
        WriteWord(block, _t.ArrayCountOffset, count);
        string sym = "sa_" + StaticSymbol(f);
        DataItem item = new(sym, block)
        {
            Align = _t.Align64, FromLibrary = IsLibrary(f.Owner), SystemCode = SystemCode(f.Owner), SourcePath = SourcePathOf(f), Exported = false,
            NoReferences = table.Element != "string" && !MayHoldReference(element),
        };
        item.Relocs.Add(new DataReloc(0, SequenceDescriptor(ElementKey(element), stride, isString: false, elementType: element), _t.DescriptorBytes));
        for (int i = 0; i < count && !table.Zeroed; i++)
        {
            int at = _t.ArrayHeaderBytes + i * stride;
            switch (table.Element)
            {
                case "string":
                    if (table.Strings[i] is string text)
                    {
                        item.Relocs.Add(new DataReloc(at, InternString(text), 0));
                    }
                    break;
                case "float":
                    BitConverter.TryWriteBytes(block.AsSpan(at, 4), (float)table.Reals[i]);
                    break;
                case "double":
                    BitConverter.TryWriteBytes(block.AsSpan(at, 8), table.Reals[i]);
                    break;
                default:
                    for (int b = 0; b < stride; b++)
                    {
                        block[at + b] = (byte)(table.Integers[i] >> (8 * b));
                    }
                    break;
            }
        }
        _m.Data.Add(item);
        return sym;
    }

    /// <summary>
    /// A STATIC'S CONSTANT AS DATA (FieldDecl.StaticConstant): the field's
    /// word laid down holding its value -- a scalar's bits, or a string
    /// literal's address (InternString) -- so the store the type's
    /// initialiser would have made is never run. Read-only data where the
    /// field is `static readonly` and the type has no static constructor,
    /// which alone may assign it again (as StaticArrayData's field). False
    /// when the field has none.
    /// </summary>
    private bool StaticConstantData(FieldSymbol f, int size)
    {
        if (f.Owner.Decl is not TypeDecl owner) return false;
        // ONE LOOK AT A TYPE'S MEMBERS, not one for each of its statics (a
        // table of registers has thousands): its constant fields by name and
        // whether it has a static constructor.
        if (!_staticConstants.TryGetValue(owner, out var known))
        {
            Dictionary<string, FieldDecl> constants = new(StringComparer.Ordinal);
            foreach (FieldDecl d in owner.Members.OfType<FieldDecl>()) if (d.StaticConstant is not null) constants.TryAdd(d.Name, d);
            bool constructor = owner.Members.OfType<MethodDecl>().Any(m => (m.IsCtor && m.Mods.HasFlag(Mods.Static)) || m.Name == "StaticConstructorBody$");
            _staticConstants[owner] = known = (constants, constructor);
        }
        if (!known.Constants.TryGetValue(f.Name, out FieldDecl? declared) || declared.StaticConstant is not { } constant) return false;
        bool fixedField = declared.Mods.HasFlag(Mods.Readonly) && !known.Constructor;
        byte[] block = new byte[Math.Max(size, constant.Element == "string" ? _t.WordSize : 1)];
        switch (constant.Element)
        {
            case "string":
                break;
            case "float":
                BitConverter.TryWriteBytes(block.AsSpan(0, 4), (float)constant.Real);
                break;
            case "double":
                BitConverter.TryWriteBytes(block.AsSpan(0, 8), constant.Real);
                break;
            default:
                for (int b = 0; b < block.Length && b < 8; b++) block[b] = (byte)(constant.Integer >> (8 * b));
                break;
        }
        NoteStatic(StaticSymbol(f), f, ReadOnlyStatic(f));
        DataItem holder = new(StaticSymbol(f), block)
        {
            Align = AlignFor(block.Length, _t.Align64), FromLibrary = IsLibrary(f.Owner), SystemCode = SystemCode(f.Owner), SourcePath = SourcePathOf(f),
            ReadOnly = fixedField, Volatile = f.Volatile,
            // Out of the collector's roots only where the word can never be
            // an address (NeverAddress): a long or a nint may be made one later.
            NoReferences = constant.Element != "string" && NeverAddress(f.Type),
            SourceFile = declared.File, Line = declared.Line, Display = f.Owner.Name + "." + f.Name,
        };
        if (constant.Text is string text) holder.Relocs.Add(new DataReloc(0, InternString(text), 0));
        _m.Data.Add(holder);
        return true;
    }

    private readonly Dictionary<TypeDecl, (Dictionary<string, FieldDecl> Constants, bool Constructor)> _staticConstants = new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<string, string> _utf8Data = new(StringComparer.Ordinal);

    /// <summary>
    /// A <c>"text"u8</c> literal typed ReadOnlySpan&lt;byte&gt;: a HEADERLESS
    /// BLOB, read-only, its byte count (32 bits) and then its bytes and a zero
    /// byte past them (C#'s u8 literal is followed by one, for a pointer
    /// handed to native code), once for each distinct literal. The span is
    /// its pointer form over the bytes (EmitNew), so it is no object: nothing
    /// a loader writes, in an image that moves.
    /// </summary>
    private string Utf8Blob(byte[] text)
    {
        string key = "b" + System.Convert.ToHexString(text);
        if (_utf8Data.TryGetValue(key, out string? known)) return known;
        byte[] block = new byte[(Utf8BlobBytesAt + text.Length + 1 + 3) / 4 * 4];
        Put32(block, 0, text.Length);
        Array.Copy(text, 0, block, Utf8BlobBytesAt, text.Length);
        string sym = "u8b_" + System.Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(text))[..16] + "_" + _utf8Data.Count;
        _m.Data.Add(new DataItem(sym, block) { Align = 4, Exported = false, NoReferences = true, ReadOnly = true });
        _utf8Data[key] = sym;
        return sym;
    }

    /// <summary>Where a u8 blob's bytes start, past its count.</summary>
    private const int Utf8BlobBytesAt = 4;

    /// <summary>
    /// A <c>"text"u8</c> literal's bytes as a byte array object in the data
    /// section, laid down as StaticArrayData lays one down, once for each
    /// distinct literal: the ReadOnlySpan the literal is reads it in place.
    /// </summary>
    private string Utf8Data(byte[] text)
    {
        string key = System.Convert.ToHexString(text);
        if (_utf8Data.TryGetValue(key, out string? known)) return known;
        int w = _t.WordSize;
        int bytes = (_t.ArrayHeaderBytes + text.Length + w - 1) / w * w;
        byte[] block = new byte[Math.Max(bytes, _t.ArrayHeaderBytes + w)];
        WriteWord(block, _t.ArrayCountOffset, text.Length);
        Array.Copy(text, 0, block, _t.ArrayHeaderBytes, text.Length);
        string sym = "u8_" + System.Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(text))[..16] + "_" + _utf8Data.Count;
        DataItem item = new(sym, block) { Align = _t.Align64, Exported = false, NoReferences = true, ReadOnly = true };
        item.Relocs.Add(new DataReloc(0, SequenceDescriptor(ElementKey(Type.U8), 1, isString: false, elementType: Type.U8), _t.DescriptorBytes));
        _m.Data.Add(item);
        _utf8Data[key] = sym;
        return sym;
    }

    /// <summary>
    /// A DESCRIPTOR'S NAME AS THE DATA HOLDS IT, and a throw's site: a name
    /// blob (a byte count and the bytes, read-only metadata), not a string,
    /// spelt out (String.NameText$) when it is asked for -- a name the first
    /// time, and kept (String.TypeFullName).
    /// UTF-16, every type's name was two bytes a letter, 400 KB of the GUI
    /// module, most of it generic instantiations spelling
    /// "System.Collections.Generic." over and over. Here a name is UTF-8 with
    /// bytes no name holds standing for what names say most (NameTokens):
    /// the core library's assembly (U+E000 in DescriptorName), an own
    /// assembly's bracket (U+E001 NAME U+E002), the two namespaces, and a
    /// trace row's three pieces.
    /// One object a name across the objects of a module, as a literal is
    /// (SharedLiterals).
    /// </summary>
    private string InternNameBytes(string compact)
    {
        byte[] text = NameBytes(compact);
        string key = "n" + System.Convert.ToHexString(text);
        if (_utf8Data.TryGetValue(key, out string? known)) return known;
        // A NAME BLOB (DescriptorLayout): its byte count, then its bytes --
        // metadata, no object, so no header a loader writes. Read by the
        // library's name functions through its address (String.TypeFullName).
        byte[] block = new byte[(4 + text.Length + 3) / 4 * 4];
        Put32(block, 0, text.Length);
        Array.Copy(text, 0, block, 4, text.Length);
        string sym = SharedLiterals ? "tn_" + System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(text))[..32]
            : "tn_" + _utf8Data.Count;
        _utf8Data[key] = sym;
        DataItem item = new(sym, block) { Align = 4, ReadOnly = true, Metadata = true, NoReferences = true, Exported = SharedLiterals, Coalescible = SharedLiterals };
        _m.Data.Add(item);
        return sym;
    }

    /// <summary>The bytes a name's tokens are, in the order they are tried (String.NameText$ reads them back).</summary>
    private static readonly (string Text, byte Token)[] NameTokens =
    {
        ("\uE000", 1), ("\uE001", 2), ("\uE002", 3), ("System.Collections.Generic.", 4), ("System.", 5),
        // A throw's site (Lowering.EmitThrow, Exception.Named).
        ("   at ", 6), (" in ", 7), (":line ", 8),
    };

    private static byte[] NameBytes(string compact)
    {
        List<byte> bytes = new(compact.Length);
        for (int at = 0; at < compact.Length;)
        {
            bool token = false;
            foreach ((string text, byte b) in NameTokens)
            {
                if (string.CompareOrdinal(compact, at, text, 0, text.Length) == 0)
                {
                    bytes.Add(b);
                    at += text.Length;
                    token = true;
                    break;
                }
            }
            if (token) continue;
            int length = char.IsSurrogatePair(compact, at) ? 2 : 1;
            bytes.AddRange(System.Text.Encoding.UTF8.GetBytes(compact.Substring(at, length)));
            at += length;
        }
        return bytes.ToArray();
    }

    /// <summary>
    /// The largest power of two that divides <paramref name="size"/>, capped
    /// at <paramref name="max"/>. Section/symbol alignment must be a power of
    /// two (or one); <c>size</c> itself is not one for an aggregate whose
    /// members do not add up to a power of two (e.g. a 3-byte struct of three
    /// bytes), so it cannot be used as the alignment directly the way it can
    /// for a primitive.
    /// </summary>
    private static int AlignFor(int size, int max)
    {
        int a = 1;
        while (a * 2 <= size && a * 2 <= max)
        {
            a *= 2;
        }
        return a;
    }

    /// <summary>
    /// This thread's block. On Linux the self pointer at gs:[0], through a
    /// machine intrinsic so that no pass moves it across a change of GS; with
    /// no operating system, the one word of .bss that names the only block.
    /// </summary>
    private VReg ThreadBlockOf(Builder e)
    {
        if (Freestanding && !TlsGs && !Windows)
        {
            return e.Load(IrTypes.Word, new SymOperand(ThreadBlockSelf));
        }
        return e.Call(MachineIntrinsics.ThreadBlock, IrTypes.Word)!;
    }

    /// <summary>This thread's block, in the builder the current method uses.</summary>
    private VReg ThreadBlockNow() => ThreadBlockOf(_e);

    private int _sealed;

    /// <summary>
    /// Every block ends in a terminator. The block a statement after a
    /// `throw` or a `return` would have gone into is dead but exists, and
    /// without the optimiser nothing removes it.
    /// </summary>
    private void SealFunctions()
    {
        for (; _sealed < _m.Functions.Count; _sealed++)
        {
            foreach (Block b in _m.Functions[_sealed].Blocks)
            {
                if (b.Terminator is null)
                {
                    b.Instrs.Add(new Instr { Op = Opcode.Unreachable });
                }
            }
        }
    }

    /// <summary>Whether a method lives in another image and is an import here.</summary>
    private static bool IsExternal(MethodSymbol m)
        => m.Owner.Decl?.External == true && !(m.Owner.Decl?.Specialised == true || m.Decl?.LocalCopy == true);

    private void Require(MethodSymbol call)
    {
        MethodSymbol m = Canonical(call);
        if (Emits(m) && _required.Add(m))
        {
            if (m is { Name: "GetValues", Static: true, Params.Count: 1 } && m.Owner.IsEnumClass) _enumValuesRequired = true;
            if (Why is not null) _requiredBy[m] = _method;
            _work.Enqueue(m);
        }
    }

    /// <summary>--why NAME: the chain of methods that required the method whose label is NAME, said once lowering is done.</summary>
    public static string? Why { get; set; }

    private readonly Dictionary<MethodSymbol, MethodSymbol?> _requiredBy = new(ReferenceEqualityComparer.Instance);

    /// <summary>The chain --why asks for, from the method named to the root that first required it.</summary>
    private void SayWhy()
    {
        if (Why is null) return;
        MethodSymbol? m = _requiredBy.Keys.FirstOrDefault(r => CallLabel(r) == Why || r.Owner.Name + "." + r.Name == Why);
        if (m is null)
        {
            Console.Error.WriteLine("why: " + Why + " was not required");
            return;
        }
        HashSet<MethodSymbol> seen = new(ReferenceEqualityComparer.Instance);
        for (MethodSymbol? at = m; at is not null && seen.Add(at); at = _requiredBy.GetValueOrDefault(at))
            Console.Error.WriteLine("why: " + at.Owner.Name + "." + at.Name + "  (" + CallLabel(at) + ")");
        Console.Error.WriteLine("why: (a root)");
    }

    /// <summary>
    /// Whether a method has a body of its own to lay down. A prelude
    /// declaration is an intrinsic, a template's method has no code until
    /// it is instantiated, and a word-shaped instantiation's method is the
    /// canonical copy's -- see Canonical.
    /// </summary>
    /// <summary>
    /// Whether values of a tuple shape can be made: no item a template's own
    /// parameter, a pointer, or a type that did not resolve where the shape
    /// was met. A shape over `(T, U)` has members to name and none to emit.
    /// </summary>
    private static bool ConcreteShape(TypeSymbol shape)
        => shape.Fields.All(f => f.Static || !(f.Type.IsError || f.Type.ParamName is not null || f.Type.IsPointer || f.Type.Function is not null
            || f.Type.Prim == Prim.Void && f.Type.Symbol is null && !f.Type.IsArray));

    /// <summary>
    /// Whether a method is defined by another image -- its type the kernel's
    /// or a module's this one is built on, read from their index -- and not
    /// here: not a copy made here (LocalCopy), nor an implementation this
    /// image owns (Emits). Its body may be at hand all the same, as the index
    /// keeps some.
    /// </summary>
    public static bool DefinedElsewhere(MethodSymbol m)
        => m.Decl is { LocalCopy: false } d && !(d.OwnedImplementation ?? m.Owner.Decl?.Elsewhere != true);

    /// <summary>
    /// Whether a call to a method could be to another image's $inside copy
    /// (InsideElsewhere): defined there (DefinedElsewhere), called by its own
    /// label -- not a generic one's, nor a shared canonical copy's, whose
    /// labels are not the method's -- and not async, as a copy is made
    /// (CopiesInside).
    /// </summary>
    public static bool InsideCandidate(MethodSymbol m)
        => DefinedElsewhere(m) && !m.Async && m.Owner.Decl?.Canon is null
        && m.Owner.Decl?.TypeParams.Count is null or 0 && m.Decl?.TypeParams.Count is null or 0;

    private static bool Emits(MethodSymbol m)
        // A TUPLE SHAPE'S METHODS HAVE NO DECLARATION: they are written here,
        // in EmitTupleMethod, and a vtable slot pointing at one is a symbol
        // something has to define.
        => m.Decl is null
        && m.Owner.Kind == TypeKind.Struct && IsTupleShape(m.Owner) && ConcreteShape(m.Owner)
        || m.Decl?.Body != null && m.Decl.File != "<prelude>"
        && !IsExternal(m) && (m.Decl?.LocalCopy == true || (m.Decl?.OwnedImplementation ?? m.Owner.Decl?.Elsewhere != true))
        && (m.Owner.Decl?.Canon is null || m.Decl?.OwnCode == true)
        && m.Owner.Decl?.TypeParams.Count is null or 0
        && m.Decl?.TypeParams.Count is null or 0;

    /// <summary>
    /// The method actually compiled for a call. Every word-shaped
    /// instantiation of a template shares the canonical copy's code, so a
    /// call on List&lt;string&gt; lands in List$__canon's method, found by
    /// its position in the template.
    /// </summary>
    private MethodSymbol Canonical(MethodSymbol m)
    {
        // AN INSTANTIATION'S OWN CODE (MethodDecl.OwnCode) is its own.
        if (m.Decl is { OwnCode: true }) return m;
        if (m.Owner.Decl?.Canon is not string canon || m.Decl is null)
        {
            return m;
        }
        if (!_b.Types.TryGetValue(canon, out TypeSymbol? owner))
        {
            return m;
        }
        // A CONSTRUCTOR NOBODY WROTE has no place in the template: a type with
        // field initialisers and no constructor is given one (Binder's
        // Initialisers) on the copy itself when the copy was made before the
        // template had it. The canonical copy was given its own the same way,
        // and a copy's members are never emitted -- the call has to reach
        // that one, or it names a symbol nothing defines (Shelf<string>, made
        // in one round of specialisation, calling a constructor only the
        // canonical Shelf has).
        if (m.Decl.TemplateIndex < 0)
        {
            if (!m.IsCtor) return m;
            foreach (MethodSymbol c in owner.Methods)
                if (c.IsCtor && c.Static == m.Static && c.Decl is { TemplateIndex: < 0 } && c.Params.Count == m.Params.Count) return c;
            return m;
        }
        MethodSymbol? byName = null;

        foreach (MethodSymbol c in owner.Methods)
        {
            if (c.Decl?.TemplateIndex == m.Decl.TemplateIndex
                && (c.Name == m.Name || (c.IsCtor && m.IsCtor)))
            {
                return c;
            }

            if (c.Name == m.Name)
            {
                byName = c;
            }
        }

        // AND THE NAME ALONE IS ENOUGH FOR A SPECIALISED COPY.
        //
        // A copy's name already carries the template's position and its type
        // arguments, so two members of that name in one class are the same
        // copy. Its OWN position is not the template's -- a copy is added
        // wherever the class happened to end, and the canonical class ends
        // somewhere else than the instantiation does. Requiring the two
        // positions to agree left `List$Sym.OfType$LocalSym$29` calling a
        // symbol nothing defines, while the body sat in List$__canon under
        // exactly that name.
        //
        // The position is still what tells two ORDINARY overloads apart, which
        // is why it is tried first and this is the fallback.
        return byName ?? m;
    }

    /// <summary>The label a call to a method is aimed at: its canonical copy's.</summary>
    private string CallLabel(MethodSymbol m) => Label(Canonical(m));

    /// <summary>
    /// The array `static Main(string[] args)` is handed: every word on the
    /// entry stack after the program's own name, which is what C# gives Main
    /// and what .NET's Environment.GetCommandLineArgs gives less its first
    /// element. Built here, in the entry, because Main is an ordinary
    /// function with no source behind it, and because the library that knows
    /// how to read the stack -- Environment -- is not linked into a
    /// freestanding image, where a Main taking arguments simply gets none.
    /// </summary>
    private VReg EntryArgs(MethodSymbol entry)
    {
        Type element = entry.Params[0].Type.Element ?? Type.String;

        MethodSymbol? all = _b.Types.TryGetValue("Environment", out TypeSymbol? env)
            ? env.FindMethods("GetCommandLineArgs").FirstOrDefault(m => m.Static && m.Params.Count == 0)
            : null;

        if (all is null)
        {
            return _e.Address(EmptyArgs(element));
        }

        Require(all);
        VReg whole = _e.Call(CallLabel(all), IrTypes.Word)!;
        VReg count = CountOf(_e, whole);
        VReg rest = _f.NewReg(IrType.I32, "argn");
        _e.CopyTo(rest, R(_e.Binary(Opcode.Sub, count, 1)));

        // A program invoked with no name at all -- which nothing does, and
        // which a bad loader could -- would ask for an array of minus one.
        Block trim = _f.NewBlock("argtrim");
        Block build = _f.NewBlock("argbuild");
        _e.Branch(_e.Binary(Opcode.LtS, rest, 1), trim, build);
        _e.SetBlock(trim);
        _e.CopyTo(rest, Imm(0, IrType.I32));
        _e.Jump(build);
        _e.SetBlock(build);

        VReg made = AllocateArray(entry.Decl!, rest, element);
        VReg i = _f.NewReg(IrType.I32, "argi");
        _e.CopyTo(i, Imm(0, IrType.I32));

        Block test = _f.NewBlock("argtest");
        Block body = _f.NewBlock("argbody");
        Block done = _f.NewBlock("argdone");
        _e.Jump(test);
        _e.SetBlock(test);
        _e.Branch(_e.Binary(Opcode.LtS, R(i), R(rest), IrType.I32), body, done);
        _e.SetBlock(body);
        VReg from = _e.Binary(Opcode.Add, i, 1);
        VReg word = LoadElement(whole, from, element, entry.Decl!);
        StorePlace(ElementPlace(made, i, Type.ArrayOf(element), element, entry.Decl!), word);
        _e.CopyTo(i, R(_e.Binary(Opcode.Add, i, 1)));
        _e.Jump(test);
        _e.SetBlock(done);
        return made;
    }

    /// <summary>
    /// The program's entry: sets aside the initial stack pointer for the
    /// runtime, runs every static initialiser in declaration order, calls
    /// Main, and exits through the runtime with what Main returned. `_start`
    /// is what the ELF entry names and what ld-linux jumps to.
    /// </summary>
    private void EmitEntry(MethodSymbol entry)
    {
        // NO SOURCE FILE: the entry stub is the one function nobody wrote, so
        // a stack trace names it and stops rather than pointing at a line of
        // whichever file happened to be first on the command line.
        Function f = new(EntryName, IrType.Void) { ProgramEntry = true };
        Block b0 = f.NewBlock("entry");
        Builder e = new(f, b0);

        // The stack as the loader left it -- argc at the top -- not as the
        // prologue left it. The frame pointer is the entry stack pointer less
        // one pushed word, whatever else the prologue saves after it; the
        // stack pointer here would already be below the callee-saved pushes.
        //
        // Freestanding, nobody left anything there: see Freestanding above.
        VReg? entrySp = null;
        VReg? loaderFini = null;

        if (!Freestanding)
        {
            // The loader's finaliser, in RDX/EDX at the first instruction
            // (the System V process entry): what C's startup registers so the
            // libraries' destructors run at exit. First, before anything can
            // use the register.
            loaderFini = e.Call(MachineIntrinsics.LoaderFini, IrTypes.Word)!;
            // A double rounded once, to a double, on the x87 too: what the
            // SSE arithmetic of x86-64 and of .NET answers.
            if (Target.Current.WordSize == 4)
            {
                e.Call(MachineIntrinsics.DoublePrecision, IrType.Void);
            }
            VReg fp = e.Reg(IrTypes.Word, "fp");
            e.Emit(Opcode.FramePointer, fp);
            entrySp = e.Binary(Opcode.Add, fp, Target.Current.WordSize);
        }
        else
        {
            // Nothing zeroed .bss: a flat image is whatever bytes the loader
            // copied and then whatever the memory after them held. A boot
            // sector has no room to clear it, so the image clears itself,
            // first thing, between the symbols the linker defines.
            //
            // Unless an assembly startup got there first: it has to clear .bss
            // before it puts the stack there, so by the time it calls this
            // stub the clear has happened and doing it again would wipe the
            // return address out from under the call.
            if (EntryClearsBss)
            {
                VReg bssStart = e.Address("__bss_start");
                VReg bssEnd = e.Address("_end");
                VReg bssBytes = e.Binary(Opcode.Sub, bssEnd, bssStart);
                e.Emit(Opcode.MemSet, null, RegOperand.Of(bssStart), new ImmOperand(0, IrType.I32), RegOperand.Of(bssBytes));
            }

            // A DOUBLE ROUNDED ONCE here too, as a hosted image's is: a
            // freestanding image's floating point is the x87's always, and a
            // reset processor's precision is the extended format's, where the
            // double-double steps Math rests on round twice. The profile has
            // an FPU -- none is refused (Driver) -- and the selection emits
            // nothing without one.
            if (Target.Current.WordSize == 4)
            {
                e.Call(MachineIntrinsics.DoublePrecision, IrType.Void);
            }

            // With no operating system there is one thread, and its block is
            // the one in .bss: the word that finds it is filled in here, after
            // the clear that would otherwise undo it, so nothing on this
            // target needs a set-up call before a `try` or a `new`.
            VReg only = e.Address(ThreadBlock0);
            e.Store(new SymOperand(ThreadBlockSelf), RegOperand.Of(only));
            e.Store(only, only, TlsSelf);

            // AND WHERE ITS STACK BEGINS, which is where the collector's scan
            // of it ends. This was left out "because nobody left anything
            // there" -- true of argc and argv, and beside the point: with the
            // base at zero the scan ran from the stack pointer up to nothing,
            // so a freestanding program's stack was NEVER SCANNED and every
            // object held only by a local was the sweep's to take. A boot
            // loader lost a directory block it was in the middle of reading
            // the first time it had allocated enough to collect; a kernel ran
            // its whole start-up that way -- probing, mounting, loading the
            // first program -- until the first trap from a program set the
            // base for it, and survived or did not according to where its
            // start-up's few collections happened to fall. Whatever called
            // this stub, its frame is above this one and holds nothing of
            // ours: the frame pointer plus the pushed word is the top.
            // Under --tls-gs into the block GS names, which is the one the
            // runtime registers (Sys.ThreadBlock): one the entry pointed
            // somewhere else had its base left at zero.
            VReg top = e.Reg(IrTypes.Word, "fp");
            e.Emit(Opcode.FramePointer, top);
            e.Store(TlsGs ? ThreadBlockOf(e) : only, e.Binary(Opcode.Add, top, Target.Current.WordSize), TlsStackBase / 4 * Target.Current.WordSize);
        }

        // Linux: the block goes behind a GDT entry and GS names it. This is
        // the first call the program makes, because every `try` and every
        // allocation after it reads the block.
        bool initializedThreadBlock = false;
        if (!Freestanding && RuntimeMethod("StartThreadBlock", 0) is MethodSymbol block)
        {
            Require(block);
            e.Call(CallLabel(block), IrType.Void);
            initializedThreadBlock = true;
        }

        // The stack as the loader left it is the top of this thread's stack,
        // which is where the collector's scan of it ends.
        if (entrySp is not null && initializedThreadBlock)
        {
            e.Store(ThreadBlockOf(e), entrySp, TlsStackBase / 4 * Target.Current.WordSize);
        }

        // THE IMAGE'S KNOBS, BEFORE ANYTHING ALLOCATES: the collector reads
        // its settings as it starts, at the first allocation, and from here
        // on any call may make one. One literal, every NAME=VALUE ended by a
        // NUL, so handing it over allocates nothing, and a shared runtime
        // takes it as a static one does.
        if (RuntimeKnobs.Count > 0 && RuntimeMethod("UseKnobs", 1) is MethodSymbol knobs)
        {
            Require(knobs);
            e.Call(CallLabel(knobs), IrType.Void, R(e.Address(InternString(string.Join('\0', RuntimeKnobs) + "\0"))));
        }

        // The collector cannot scan a stack it does not know about; the main
        // thread's is registered the same way every other thread's is.
        if (RuntimeMethod("StartThread", 0) is MethodSymbol join)
        {
            Require(join);
            e.Call(CallLabel(join), IrType.Void);
        }

        // A FAULT SAYS WHERE IT WAS, from the first instruction of the
        // program's own: the runtime's report of a segmentation fault, as
        // .NET's (Runtime.ArmFaultReport). A shared image arms it as it
        // begins; a static one has no BeginImage and arms it here.
        if (!Freestanding && RuntimeMethod("ArmFaultReport", 0) is MethodSymbol arm)
        {
            Require(arm);
            e.Call(CallLabel(arm), IrType.Void);
        }

        // WITH A SHARED RUNTIME, THIS IMAGE INTRODUCES ITSELF. The library's
        // `__data_start`, `_end` and `__corsac_frames` are the library's own,
        // and nothing in it can discover a second image; the program's
        // statics would never be scanned and its frames would have no names.
        if (Dynamic || AnyNativeImports())
        {
            // The libraries first, if nobody else ran their initialisers --
            // which is the case under a loader that cannot call into the
            // program, and not the case under ld-linux. StartImages decides;
            // it is handed this program's own _DYNAMIC because the runtime's
            // copy of that symbol is the runtime's, and the entry's stack
            // (argc, argv, envp for the initialisers, as ld.so gives them; 0
            // where there is none).
            if (RuntimeMethod("StartImages", 2) is MethodSymbol images)
            {
                Require(images);
                e.Call(CallLabel(images), IrType.Void,
                    RegOperand.Of(WordAddress(e, "_DYNAMIC")), entrySp is not null ? RegOperand.Of(entrySp) : new ImmOperand(0, IrTypes.Word));
            }
            EmitBeginImage(e);
        }

        // NO STATIC INITIALISERS RUN HERE ANY MORE. They used to, in source
        // order, and in a freestanding image that is before there is a heap:
        // a `static byte[] table = new byte[24];` in any file the kernel
        // linked brought it down at entry. Each type's now runs the first time
        // anything touches it -- see Lowering.StaticInit -- which is both
        // C#'s rule and the only one a kernel can live with.

        Require(entry);

        // UNDER A C LIBRARY, C'S STARTUP RUNS FIRST. A dynamically linked C
        // program is entered through __libc_start_main, and so is this one
        // when a C library is loaded: it is what sets up the C library's
        // environment, program name and standard streams, and registers the
        // loader's finaliser so every library's destructors run at exit.
        // It calls back into __corsac_c_main, which runs Main exactly as
        // below. With no C library loaded StartC comes straight back, and the
        // program carries on here.
        if (!Freestanding && (Dynamic || AnyNativeImports()) && entrySp is not null && loaderFini is not null
            && RuntimeMethod("StartC", 3) is MethodSymbol startC)
        {
            // WITHOUT PARAMETERS, though C calls it main(argc, argv, envp):
            // it reads none of them (the arguments are found from the entry's
            // stack, entrySp), C takes its three words off again itself, and
            // a function declared with them would look for them where this
            // language's calls put three words -- in registers on i386 (the
            // x86 backend's RegisterArgs) -- which C does not.
            Function cMain = new(CMainName, IrType.I32);
            Builder ce = new(cMain, cMain.NewBlock("entry"));
            if (RuntimeMethod("ReturnFromC", 0) is MethodSymbol back)
            {
                Require(back);
                ce.Call(CallLabel(back), IrType.Void);
            }
            EmitRunMain(entry, cMain, ce);
            _m.Functions.Add(cMain);

            Require(startC);
            // AS THE WORDS StartC TAKES, as every hook of this stub is handed
            // its words (WordAddress): a width this stub and the runtime
            // disagree on is a calling convention broken -- three 32-bit
            // words pushed once for three 64-bit parameters, StartC read the
            // C main's address as its stack, and every [DllImport] program
            // linked as separate units jumped to nothing (700-703).
            e.Call(CallLabel(startC), IrType.Void,
                RegOperand.Of(loaderFini), RegOperand.Of(entrySp), RegOperand.Of(WordAddress(e, CMainName)));
        }

        EmitRunMain(entry, f, e);

        // The optimiser rewrites allocations after lowering -- an owned
        // object gains a Free, a program that needs no collector has its
        // allocation and frees retargeted to the manual heap -- and the
        // worklist only lowers what the program reaches. These are reached by
        // the optimiser, so they are rooted here; the inliner drops whichever
        // end up unused.
        foreach (string helper in new[] { "AllocManual", "AllocManualObject", "Free", "FreeManual", "ManualObject" })
        {
            if (RuntimeMethod(helper, 1) is MethodSymbol rooted)
            {
                Require(rooted);
            }
        }
        // And the free of an owned object's field (Escape's owned fields),
        // and of an owned variable's previous value (owned variables).
        if (RuntimeMethod("FreeField", 2) is MethodSymbol fieldFree)
        {
            Require(fieldFree);
        }
        if (RuntimeMethod("FreeReplaced", 2) is MethodSymbol replacedFree)
        {
            Require(replacedFree);
        }

        _m.Functions.Add(f);
        _m.Entry = EntryName;
    }

    /// <summary>What C's startup calls as main when it runs first: see EmitEntry.</summary>
    private const string CMainName = "__corsac_c_main";

    /// <summary>
    /// The rest of the entry, from Main's own type on: into <paramref name="f"/>,
    /// which is the entry stub or the C library's main.
    /// </summary>
    private void EmitRunMain(MethodSymbol entry, Function f, Builder e)
    {
        // WHAT MAIN WAS DECLARED TO TAKE. `static int Main(string[] args)` is
        // one of the four shapes C# allows, and the stub called it with no
        // arguments at all: the program read whatever the register happened to
        // hold as an array. The words are on the entry stack, where the
        // library already knows how to find them; Main's own array is that one
        // WITHOUT the program's name, which is the difference between Main's
        // args and Environment.GetCommandLineArgs in .NET too.
        _f = f;
        _e = e;
        // A block made on demand for this function belongs to it alone: the
        // entry stub and the C library's main are both written from here,
        // and a bounds check in the second must not jump into the first.
        _boundsFail = null;

        // THE MODULE INITIALISERS RUN FIRST, as .NET runs a module's before
        // any of its code: every unit's [ModuleInitializer] methods, in link
        // order, through a function the link makes -- the return alone when
        // no unit has one (Linker.ProgramInitializers).
        e.Call(Corsac.Lang.Elf.Linker.ProgramInitName, IrType.Void);

        // MAIN'S OWN TYPE IS TOUCHED BEFORE MAIN RUNS, which is what C# does
        // and what the three ordinary triggers cannot do: a static method of a
        // type reached from another method of that type is skipped, because
        // something must already have entered the type -- and Main is the one
        // entry nothing else made. Without this, os/bin/uniq's `static Stream
        // _out = Console.OpenStandardOutput();` was never run and the program
        // wrote through a null stream.
        TouchType(entry.Owner);

        Operand[] passed = entry.Params.Count == 1
            ? new Operand[] { RegOperand.Of(EntryArgs(entry)) }
            : Array.Empty<Operand>();

        Operand code;
        if (entry.Async)
        {
            // `async Task Main`: run the scheduler until the task is done,
            // then exit with what Task<int> holds, or zero.
            VReg task = e.Call(CallLabel(entry), IrTypes.Word, passed)!;
            _f = f;
            _e = e;
            if (AsyncRuntimeMethod(entry.Decl!, "RunMain", 1) is MethodSymbol runMain)
            {
                e.Call(CallLabel(runMain), IrType.Void, RegOperand.Of(task));
            }
            Type result = AsyncResultType(entry.Returns);
            if (!result.IsVoid && entry.Returns.Symbol?.FindMethods("get_Result").FirstOrDefault(g => g.Params.Count == 0) is MethodSymbol getResult)
            {
                VReg value = CallMethod(getResult, task, new List<Operand> { RegOperand.Of(task) })!;
                code = RegOperand.Of(Narrow(e, value, result, Type.I32));
            }
            else
            {
                code = new ImmOperand(0, IrType.I32);
            }
        }
        else if (entry.Returns.IsVoid)
        {
            e.Call(CallLabel(entry), IrType.Void, passed);
            code = new ImmOperand(0, IrType.I32);
        }
        else
        {
            VReg r = e.Call(CallLabel(entry), IrTypes.Of(entry.Returns), passed)!;
            code = RegOperand.Of(Narrow(e, r, entry.Returns, Type.I32));
        }

        MethodSymbol? exit = RuntimeMethod("Exit", 1);
        if (exit is not null)
        {
            Require(exit);
            e.Call(CallLabel(exit), IrType.Void, code);
        }
        else if (Freestanding)
        {
            // NO RUNTIME AND NO SYSTEM: nothing to hand the code to, and an
            // `int 0x80` with no handler triple-faulted. The processor stops,
            // interrupts off, as the bare-metal runtime's own Exit ends.
            e.Call(Corsac.Lang.X86.MachineIntrinsics.Cli, IrType.Void);
            Block halt = e.Function.NewBlock("halt");
            e.Jump(halt);
            e.SetBlock(halt);
            e.Call(Corsac.Lang.X86.MachineIntrinsics.Hlt, IrType.Void);
            e.Jump(halt);
            return;
        }
        else
        {
            e.Syscall(new ImmOperand(_t.ExitSyscall, IrTypes.Word), new[] { code });
        }
        e.Unreachable();
    }

    /// <summary>
    /// WHAT THE LOADER CALLS WHEN IT BRINGS THIS LIBRARY IN. Every image
    /// carries its own statics and its own frame table, and the runtime can
    /// find neither from the other side of a shared-object boundary: the
    /// linker's `__data_start`, `_end` and `__corsac_frames` name one image
    /// each, and in the runtime they name the runtime's. So each library
    /// introduces itself, and the collector scans its statics and a stack
    /// trace can name its functions.
    ///
    /// DT_INIT and not an initialiser the first caller runs, because a
    /// library's statics have to be scannable before the first collection
    /// and not before the first call into that library -- the two are not
    /// the same moment, and the collection can be the earlier one.
    /// </summary>
    private void EmitSharedInit()
    {
        Function f = new(SharedInitName, IrType.Void);
        Block b0 = f.NewBlock("entry");
        Builder e = new(f, b0);
        _f = f;
        _e = e;

        // ONCE, however many times it is called. On Linux the dynamic linker
        // runs this before the program is entered; where the loader is a
        // kernel it cannot, and the program's startup walks the link map and
        // runs it instead. A word of .bss is cheaper than deciding which of
        // those happened.
        string done = SharedInitName + "_done";
        _m.Data.Add(new DataItem(done, new byte[_t.WordSize])
        {
            Zero = true, Align = _t.WordSize, Exported = false,
        });

        Block run = f.NewBlock("first");
        Block already = f.NewBlock("again");
        e.Branch(e.Load(IrTypes.Word, new SymOperand(done)), already, run);
        e.SetBlock(already);
        e.Ret();
        e.SetBlock(run);
        e.Store(new SymOperand(done), new ImmOperand(1, IrTypes.Word));

        EmitBeginImage(e);
        e.Ret();
        _m.Functions.Add(f);
    }

    /// <summary>
    /// [ModuleInitializer] METHODS, which C# runs when the assembly holding
    /// them is loaded: a shared object's -- a kernel module registering its
    /// drivers, above all -- or a program's, before Main. Each is required,
    /// so it is compiled whether or not anything calls it, and named in the
    /// module's Initializers; the driver writes them into a note, and the
    /// link makes DT_INIT call them after __corsac_init (Linker.Initializers),
    /// or the program's entry before Main (Linker.ProgramInitializers).
    /// C#'s rules for one: static, no parameters, returning nothing, not
    /// generic and in no generic type.
    /// </summary>
    private void ModuleInitializers()
    {
        foreach (TypeSymbol t in _b.Types.Values)
        {
            if (t.Decl?.Elsewhere == true || t.MembersPending) continue;
            foreach (MethodSymbol m in t.Methods)
            {
                if (m.Decl is not MethodDecl d || d.OwnedImplementation == false
                    || !d.Attributes.Any(a => a.Target.Length == 0 && (a.Is("ModuleInitializer") || a.Is("System.Runtime.CompilerServices.ModuleInitializer"))))
                    continue;
                if (!m.Static || m.Params.Count != 0 || m.Returns != Type.Void || d.TypeParams.Count != 0 || t.TypeParams.Count != 0 || t.Decl?.Template is not null)
                {
                    Errors.Add(new CompileError(d.File, d.Line, d.Col,
                        $"module initializer '{t.Name}.{m.Name}' must be static, take no parameters, return void, and be neither generic nor in a generic type"));
                    continue;
                }
                Require(m);
                _m.Initializers.Add(InitializerEntry(m));
            }
        }
    }

    /// <summary>
    /// What the link's DT_INIT calls for one initialiser: its type TOUCHED
    /// first (Lowering.StaticInit), as the entry stub touches Main's, since
    /// nothing outside the type calls it and a call from inside never tests --
    /// without this `static string Greeting = ""` ran its initialiser at the
    /// first touch from elsewhere, after the module initializer had set it,
    /// and put it back.
    /// </summary>
    private string InitializerEntry(MethodSymbol m)
    {
        Function f = new(CallLabel(m) + "$module", IrType.Void);
        Builder e = new(f, f.NewBlock("entry"));
        _f = f;
        _e = e;
        _method = null;
        TouchType(m.Owner);
        e.Call(CallLabel(m), IrType.Void);
        e.Ret();
        _m.Functions.Add(f);
        return f.Name;
    }

    /// <summary>
    /// `Runtime.BeginImage(__data_start, _end, __corsac_units)`: what every
    /// image says about itself, and the three symbols that mean something
    /// different in each one.
    /// </summary>
    private void EmitBeginImage(Builder e)
    {
        if (RuntimeMethod("BeginImage", 3) is not MethodSymbol begin)
        {
            return;
        }
        Require(begin);
        e.Call(CallLabel(begin), IrType.Void,
            RegOperand.Of(WordAddress(e, "__data_start")),
            RegOperand.Of(WordAddress(e, "_end")),
            RegOperand.Of(WordAddress(e, ManagedDirectory.Symbol)));
    }

    /// <summary>A symbol's address as the `nuint` the runtime's hooks take: the machine word.</summary>
    private static VReg WordAddress(Builder e, string symbol) => e.Address(symbol);

    /// <summary>
    /// A hook the runtime library provides: by name and arity where that is
    /// one routine, by full signature where the runtime overloads it.
    /// </summary>
    private MethodSymbol? RuntimeMethod(string name, int arity, IReadOnlyList<ParamSymbol>? like = null)
    {
        if (!_b.Types.TryGetValue(RuntimeType, out TypeSymbol? rt))
        {
            return null;
        }
        // By name and arity first, so the runtime is free to declare its
        // routines in plain COR-C#; then by parameter types, never by luck:
        // overloads nothing below tells apart are refused.
        List<MethodSymbol> found = rt.Methods.Where(m => m.Name == name && m.Static && m.Params.Count == arity).ToList();
        // OVERLOADS OF ONE ARITY are told apart by their parameter types when
        // the caller has them to give: Sys.Print(string) and
        // Sys.Print(ReadOnlySpan<byte>) fall back to the Runtime.Print that
        // takes the same.
        if (found.Count > 1 && like is not null)
        {
            found = found.Where(m => m.Params.Select(p => p.Type).SequenceEqual(like.Select(p => p.Type))).ToList();
        }
        // THE HOT HELPERS are bound by their full signature, every parameter
        // one machine word, overloaded or not. Their labels (Lto.RuntimeAbi)
        // and every pass calling them pass words, so a declaration taking
        // anything else is not theirs.
        if (like is null && WordHelpers.Contains(name))
        {
            found = found.Where(m => m.Params.All(p => p.Type.Equals(Type.NUInt))).ToList();
        }
        if (found.Count > 1)
        {
            Errors.Add(new CompileError(_in, 0, 0,
                $"{RuntimeType}.{name} with {arity} parameter(s) has overloads of that arity the compiler cannot tell apart by signature"));
        }
        return found.Count == 0 ? null : found[0];
    }

    /// <summary>
    /// The runtime's hot helpers, bound as (nuint, ...): one machine word a
    /// parameter, as their labels in Lto.RuntimeAbi spell them.
    /// </summary>
    private static readonly HashSet<string> WordHelpers = new(StringComparer.Ordinal)
    {
        "Alloc", "AllocLeaf", "AllocObject", "AllocManual", "AllocManualObject", "Free", "FreeReplaced",
        "FreeOwnedReplaced", "FreeField", "KeepField", "WriteBarrier", "WriteBarrierValues", "CardMark", "CardMarkObject", "ShadeObject",
    };

    private MethodSymbol? RequireRuntime(Node at, string name, int arity, string because)
    {
        MethodSymbol? m = RuntimeMethod(name, arity);
        if (m is null)
        {
            Error(at, $"{because} needs {RuntimeType}.{name} with {arity} parameter(s), which no compiled source provides; compile with the system library");
            return null;
        }
        Require(m);
        return m;
    }

    // ---- strings, descriptors and vtables ---------------------------------------

    /// <summary>
    /// A string literal as data: the array header and the UTF-16 code units,
    /// interned by content so two spellings of one text are one object.
    /// </summary>
    private string InternString(string text)
    {
        if (_strings.TryGetValue(text, out string? sym))
        {
            return sym;
        }

        byte[] block = StringBlock(text);

        // Named and registered BEFORE the descriptor is asked for, because the
        // descriptor's own name is a string and asking for it comes back here.
        // ONE OBJECT A TEXT ACROSS OBJECTS (SharedLiterals): named by the text,
        // and certified and coalesced at the link like every other shared
        // definition -- two texts can never be taken for one, their
        // certificates differing. Per object, by order.
        sym = SharedLiterals ? "str_" + System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(block.AsSpan(_t.ArrayHeaderBytes)))[..32]
            : $"str_{_strings.Count}";
        _strings[text] = sym;
        DataItem item = new(sym, block) { ReadOnly = true, HasHeader = true, Align = _t.Align64, Exported = SharedLiterals, Coalescible = SharedLiterals };
        _m.Data.Add(item);
        item.Relocs.Add(new DataReloc(0, StringDescriptor(), _t.DescriptorBytes));
        return sym;
    }

    /// <summary>A literal's object as the data holds it: the count, its hash, its UTF-16 units.</summary>
    private byte[] StringBlock(string text)
    {
        byte[] block = new byte[_t.ArrayHeaderBytes + 2 * text.Length];
        WriteWord(block, _t.ArrayCountOffset, text.Length);
        // ITS HASH, WRITTEN IN NOW: a literal's contents are read-only (a
        // lock writes only its sync word, DataItem.HasHeader), and the
        // runtime keeps a string's hash in these four bytes the first time it
        // is asked (Runtime.StringHashCode) -- which must find it already here.
        uint hash = 2166136261;
        foreach (char unit in text) hash = (hash ^ unit) * 16777619;
        if (hash == 0) hash = 1;
        for (int i = 0; i < 4; i++) block[_t.ArrayCountOffset + 4 + i] = (byte)(hash >> (8 * i));
        for (int i = 0; i < text.Length; i++)
        {
            block[_t.ArrayHeaderBytes + 2 * i] = (byte)text[i];
            block[_t.ArrayHeaderBytes + 2 * i + 1] = (byte)(text[i] >> 8);
        }
        return block;
    }

    private void WriteWord(byte[] into, int at, long value)
    {
        for (int i = 0; i < _t.WordSize; i++)
        {
            into[at + i] = (byte)(value >> (8 * i));
        }
    }

    /// <summary>The words of a class descriptor the type tests read (TypeTest), for the folding that reads them back (Devirtualize.FoldTypeTests).</summary>
    internal const int DescriptorDepthWord = DescDepth, DescriptorDeepDisplayWord = DescDeepDisplay, DescriptorInterfacesWord = DescInterfaces;

    // THE HEADER'S WORDS (DescriptorLayout, where they are defined once):
    // each 32 bits, at Head(word) past a descriptor's start and AtAnchor(word)
    // from its anchor. Word 3 names the deep display (the display's entries
    // past the eight inline), word 5 holds the mark.
    private const int DescName = DescriptorLayout.Name, DescSize = DescriptorLayout.Size, DescDepth = DescriptorLayout.Depth,
                      DescDeepDisplay = DescriptorLayout.DeepDisplay, DescInterfaces = DescriptorLayout.Interfaces,
                      DescMark = DescriptorLayout.Mark, DescFlags = DescriptorLayout.Flags, DescPayload = DescriptorLayout.Payload,
                      DescRefMap = DescriptorLayout.RefMap, DescGcFlags = DescriptorLayout.GcFlags, DescElement = DescriptorLayout.Element,
                      // An interface's word 8, which only a class's holds a map in: its identity record (ShapeRecord).
                      DescShape = DescriptorLayout.Shape,
                      // A class's word 10, as an array's is its element's and a
                      // Nullable`1's its T's (TypeFlagNullable); 11 is its owned-field map (Escape).
                      DescTypeContext = DescriptorLayout.TypeContext;

    // DescFlags beyond a sequence's 1 and a string's 2: what Type answers.
    private const int TypeFlagValue = 4, TypeFlagEnum = 8, TypeFlagInterface = 16, TypeFlagPrimitive = 32;

    // AN INTERFACE'S BOXED FACE (BoxedFaces), in its own descriptor's flags:
    // IComparable, IFormattable, or IComparable<X> / IEquatable<X> of a
    // number, a bool, a char or a string X. Runtime.DescribedAs answers by
    // them for a box or a string, whose tables name none of these.
    private const int TypeFlagFaceComparable = 64, TypeFlagFaceFormattable = 128, TypeFlagFaceOf = 256;

    // A DELEGATE TYPE'S descriptor (an interface's, as a delegate is one
    // here): what Runtime.SameDelegateType finds of an object's delegate type.
    // Past the boxed faces' bits (64, 128, 256), which the same word holds.
    private const int TypeFlagDelegate = 512;

    // A CLASS THAT IS IEquatable<X> by an Equals(X) (TypedEquals), in its
    // descriptor's flags: what a table asks such an object is IEquatable's
    // slot, not object's Equals (KeyEqualsStub).
    private const int TypeFlagEquatable = 1024;

    // A CLASS WHOSE OBJECTS ARE DELEGATES -- a lambda's closure, a method
    // group's, a multicast -- which GetType() answers with the delegate type
    // it implements (Runtime.DelegateTypeOfObject), as .NET's Func`2 for a
    // lambda: its own name is the compiler's. Past the box kind's bits.
    private const int TypeFlagDelegateObject = 0x800000;

    // A MULTICAST DELEGATE'S CLASS: its type is its first target's (as
    // Runtime.SameDelegateType has it), read through its Items, the first
    // field: one made in a generic delegate's shared code is of that code's
    // canonical class.
    private const int TypeFlagMulticastObject = 0x1000000;

    // A NULLABLE'S DESCRIPTOR (NullableDescriptor): its element word is T's
    // own, which Nullable.GetUnderlyingType reads (the library-only Type
    // member NullableUnderlying$, Lowering.IntrinsicMember).
    private const int TypeFlagNullable = 0x2000000;

    // OBJECT'S DESCRIPTOR (ObjectDescriptor), which every object is
    // (Runtime.DescribedAs): its depth is 0, every root class's own place in
    // its display, so a test of the display found only a bare object one --
    // a shared Box<object>'s `o is T` false of everything.
    private const int TypeFlagObject = 0x4000000;

    // IConvertible'S DESCRIPTOR (BoxedFaces.Face.Convertible): a box of a
    // number but a native one, a bool, a char or an enum, and a string, is
    // one without its table naming it (Runtime.BoxedFace).
    private const int TypeFlagFaceConvertible = 0x8000000;

    // AN ABSTRACT OR STATIC CLASS'S DESCRIPTOR: what Type.IsAbstract answers
    // (an interface's by its own flag).
    private const int TypeFlagAbstract = 0x10000000;

    // A CLASS WHOSE FIELDS OWN NOTHING (CopiedChain: [FieldsOwnNothing], or
    // copied by bytes somewhere up its chain): lowering tags none of their
    // stores, so no field of it is ever found to own what it holds, and
    // freeing one of its objects frees the block alone. Read by the lifetime
    // rules from the descriptor itself, in a unit and at the link alike
    // (Escape.ClassMadeHere): one made in a function holding what it was
    // handed is a box.
    // Not 0x1000: bits 12 to 19 are a box's kind (Lowering.Box's BoxKindShift),
    // and an enum unboxed from such an object read its kind as an sbyte's.
    internal const int TypeFlagFieldsOwnNothing = 0x20000000;

    // AN INTERFACE'S WORD 11: its declared variance (VarianceRecord). Word 4,
    // as a class's, the interfaces it extends.
    private const int DescVariance = 11;

    /// <summary>
    /// The descriptor an array of these names as its element's (DescElement):
    /// a class's, an interface's, a string's, an inner array's; null for
    /// object, which every reference is, and for a value type.
    /// </summary>
    private string? ElementDescriptor(Type element)
    {
        if (element.IsArray && element.Element is Type inner)
        {
            // ITS STRIDE AS ITS OWN ARRAYS ARE MADE WITH (ElementStride): an
            // in-line struct's size, not a word -- `Stamp[]?[]` named the
            // inner arrays' descriptor with a word's stride and `new Stamp[n]`
            // with the struct's, two descriptors of one name in one unit.
            return SequenceDescriptor(ElementKey(inner), ElementStride(inner), isString: false, elementType: inner);
        }
        if (element.Prim == Prim.String)
        {
            return StringDescriptor();
        }
        if (element.IsPointer || element.IsNullableValue)
        {
            return null;
        }
        return element.Symbol switch
        {
            { Kind: TypeKind.Class } c => ClassDescriptor(c),
            { Kind: TypeKind.Interface } i => InterfaceDescriptor(i),
            _ => null,
        };
    }

    /// <summary>
    /// An array's element as its word 10 names it (SequenceDescriptor): the
    /// descriptor typeof(element) is. A reference element's as ElementDescriptor
    /// says; object's own (a bare object is an object); a value type's box,
    /// which is typeof's identity for it (PrimitiveDescriptor, BoxDescriptor);
    /// T?'s Nullable descriptor. Null for a pointer and for a type parameter.
    /// </summary>
    private string? ElementIdentity(Type element)
    {
        // An unfixed type parameter first, bare or under a `?`: no type to name.
        if (element.IsPointer || element.ParamName is not null || element.IsNullableValue && element.Underlying.ParamName is not null) return null;
        if (element.IsNullableValue) return NullableDescriptor(element);
        if (ElementDescriptor(element) is string reference) return reference;
        if (element.Symbol is { Kind: TypeKind.Struct or TypeKind.Enum }) return BoxDescriptor(element.AsNonNullable());
        if (element.Symbol is null && element.Prim != Prim.Void) return PrimitiveDescriptor(element.Prim);
        return null;
    }

    /// <summary>
    /// Bit 0 of the GC flags word: the elements of this sequence are
    /// references. Meaningful only on an array descriptor, where there is
    /// one map for every element rather than a map of the instance.
    /// </summary>
    private const int GcElementsAreReferences = 1;

    /// <summary>
    /// Whether a field of this type holds a pointer into the collected heap,
    /// so the collector must trace it and may move what it names.
    ///
    /// Nullable value types are cells on the heap and count. Structs are
    /// headerless heap blocks reached by pointer, so the word IS a heap
    /// pointer and must be traced; that the block carries no descriptor of
    /// its own is recorded in the doc as the next thing to fix.
    ///
    /// Prim.Any -- the canonical machine word a generic is compiled over --
    /// is deliberately NOT marked: it holds a reference in one instantiation
    /// and an integer in the next, and a moving collector that guessed would
    /// relocate an integer. Precision there waits for per-instantiation maps.
    /// </summary>
    /// <summary>
    /// A layout's own fields as the collector's map takes them, at `at` plus
    /// each one's offset: a struct held in line (FieldSymbol.Inline) as its
    /// fields, at theirs, all the way down, and never as the word it starts
    /// with. A captured local's field holds the ADDRESS of the shared cell, a
    /// heap pointer whatever the captured type is; String stands in for "one
    /// traced word".
    /// </summary>
    private IEnumerable<(int Offset, Corsac.Lang.Type Type)> TracedFields(TypeSymbol sym, int at)
    {
        foreach (FieldSymbol f in sym.Fields)
        {
            if (f.Static) continue;
            if (f.Inline)
            {
                foreach (var inner in TracedFields(StructOf(f.Type), at + f.Offset)) yield return inner;
                continue;
            }
            yield return (at + f.Offset, f.Boxed ? Corsac.Lang.Type.String : f.Type);
        }
    }

    private static bool HoldsReference(Corsac.Lang.Type ty)
        => ty.IsReference || ty.IsArray || ty.IsNullableValue
        || (!ty.IsPointer && ty.Symbol is { Kind: TypeKind.Struct });

    /// <summary>
    /// The reference map of one instance layout: a bitmap, one bit per word
    /// of the object from offset zero, so bit i covers the word at i *
    /// WordSize. The header words are covered and always clear.
    ///
    /// Emitted out of line and shared by nothing, because it is per type:
    ///
    ///   word 0    how many words the map covers
    ///   word 1..  the bits, least significant bit first, 32 per word
    ///
    /// A type with no reference fields gets no map at all and the descriptor
    /// slot stays null, which is the common case for a struct of numbers and
    /// saves the collector a load.
    ///
    /// A type holding a struct by pointer (`values`, ValueBlocks) has the
    /// list of them after the bits (ValueBlockList), for a MemberwiseClone to
    /// copy them by (Runtime.CopyValueBlocks); its descriptor says so
    /// (GcValueBlocks). Such a field is a traced word, so the map is there.
    /// </summary>
    private string? ReferenceMap(string key, IEnumerable<(int Offset, Corsac.Lang.Type Type)> fields, int instanceBytes,
                                 Node? at = null, IReadOnlyList<(int Offset, TypeSymbol Struct)>? values = null)
    {
        int w = _t.WordSize;
        int words = (instanceBytes + w - 1) / w;
        uint[] bits = new uint[(words + 31) / 32];
        bool any = false;

        foreach ((int offset, Corsac.Lang.Type ty) in fields)
        {
            // EVERY FIELD A STORE TREATS AS A REFERENCE (MayHoldReference):
            // a class, an array, a string -- and an `object`, and a type
            // parameter's, which HoldsReference leaves out. Left off the map,
            // an object held only in `object gate = new()` was never marked,
            // and the next collection gave its memory to something else.
            bool traced = HoldsReference(ty)
                || ((ty.Prim is Prim.Any || ty.ParamName is not null) && !ty.IsPointer && LoadSize(ty) == w);
            if (!traced || offset % w != 0)
            {
                continue;
            }
            int bit = offset / w;
            if (bit >= words)
            {
                continue;
            }
            bits[bit / 32] |= 1u << (bit % 32);
            any = true;
        }

        if (!any)
        {
            return null;
        }

        // 32-bit units on both targets (DescriptorLayout): the count of the
        // object's machine words, then the bits, 32 a unit; then the list.
        const int u = DescriptorLayout.WordBytes;
        int listAt = (1 + bits.Length) * u;
        (byte[] Words, List<DataReloc> Relocs)? listed = values is { Count: > 0 } && at is not null ? ValueBlockList(at, values, listAt) : null;
        byte[] block = new byte[listAt + (listed?.Words.Length ?? 0)];
        Put32(block, 0, words);
        for (int i = 0; i < bits.Length; i++)
        {
            Put32(block, (1 + i) * u, bits[i]);
        }
        DataItem map = new("m_" + key, block) { ReadOnly = true, Metadata = true, Exported = false, Align = u };
        if (listed is { } list)
        {
            Array.Copy(list.Words, 0, block, listAt, list.Words.Length);
            map.Relocs.AddRange(list.Relocs);
        }
        _m.Data.Add(map);
        return "m_" + key;
    }

    /// <summary>
    /// How an array's element type names its descriptor: WITHOUT a reference's
    /// `?`, at every depth. `string?[]` and `string[]` are one array at run
    /// time -- the checker converts between them with no copy -- so they
    /// must share a descriptor, or `o is string?[]` is false for the very
    /// array it names. A Nullable value's `?` stays: an `int?[]` holds cells,
    /// and is a different array.
    /// </summary>
    /// <summary>
    /// What an array's descriptor is keyed and named by: its element, spelt
    /// by the element type's KEY -- `Corsac.Lang.Ir.Operand`, not `Operand`.
    /// Spelt by simple name, two types called Operand in two namespaces
    /// shared one array descriptor, so `x is Operand[]` could not tell their
    /// arrays apart; once the descriptor named its element's, the two units
    /// that made it made it differently and the link refused the pair.
    /// </summary>
    private static string ElementKey(Type element) => Keyed(Unannotated(element));

    private static string Keyed(Type t)
    {
        if (t.IsArray && t.Element is Type inner)
        {
            return Keyed(inner) + string.Concat(Enumerable.Repeat("[]", t.ArrayRank)) + (t.Nullable ? "?" : "");
        }
        if (t.Symbol is not TypeSymbol named)
        {
            return t.ToString();
        }
        string s = named.Key;
        if (t.Args.Count > 0)
        {
            s += "<" + string.Join(", ", t.Args.Select(Keyed)) + ">";
        }
        s += new string('*', t.PointerDepth);
        return t.Nullable ? s + "?" : s;
    }

    /// <summary>
    /// An element key as .NET names the type: `System.Int32` for `int`, and
    /// `System.Int32[]` for `int[]`, which is what an array's GetType() says.
    /// A declared type's key is already its name.
    /// </summary>
    /// <summary>
    /// What .NET's Type.FullName answers for a declared type: its namespace
    /// and then its name, a nested type after its outer ones with `+` --
    /// `System.IO.IOException`, `Corsac.Lang.Parser+State`. The library's
    /// global types are System's, as they are to the checker
    /// (Binder.LibraryGlobal): `System.NotSupportedException`; a program's
    /// moved aside is named as written (TypeDecl.ProgramHome). A
    /// specialisation, a tuple or a closure keeps the name it was made with.
    /// Type.Name is the part after the last `.` or `+` (String.TypeName).
    /// </summary>
    private string FullTypeName(TypeSymbol t)
    {
        // A RECTANGULAR ARRAY AS .NET NAMES IT, its element's name and its
        // rank's commas -- System.Int32[,] -- not its class's.
        if (RectangularRank(t) is int rank and > 0)
        {
            return DotNetTypeName(t.TemplateArgTypes[0]) + "[" + new string(',', rank - 1) + "]";
        }
        if (t.Kind == TypeKind.Struct && t.Structural && IsTupleShape(t))
        {
            return TupleFullName(t.Fields.Where(f => !f.Static).Select(f => f.Type).ToList());
        }
        // A SPECIALISATION AS .NET NAMES ONE: its template's full name, the
        // arity after a backtick, and each argument assembly-qualified --
        // System.Collections.Generic.List`1[[System.Int32, System.Private.
        // CoreLib, ...]] -- and so Name is List`1, as GetType().Name says.
        if (t.Decl is { Specialised: true, Template: string template } made && t.TemplateArgTypes.Count == made.TemplateArgs.Count
            && t.TemplateArgTypes.Count > 0 && t.TemplateArgTypes.All(a => !a.IsError && a.ParamName is null))
        {
            string[] parts = NestedParts(template, made.Namespace);
            string home = made.Namespace.Length > 0 ? made.Namespace : SystemType(t) ? LibraryHome(parts[0]) : "";
            string head = (home.Length > 0 ? home + "." : "") + NestedHead(parts, made.Namespace, t.TemplateArgTypes.Count);
            return head + "[" + string.Join(",", t.TemplateArgTypes.Select(a => "[" + QualifiedName(a) + "]")) + "]";
        }
        if (t.Decl is not TypeDecl d || d.Specialised || t.Structural)
        {
            return t.Name;
        }
        // A GLOBAL TYPE'S HOME IS System ONLY IF THE SYSTEM LIBRARY DECLARES
        // IT. FromLibrary says only that its source was compiled as a
        // library -- every unit of a project after the first is (--lib) --
        // so the unit declaring a kernel's global type named it System.X and
        // every other unit, reading it from the index, plain X: List<X> was
        // two certificates, and the link refused the shared instance.
        string space = d.Namespace.Length > 0 ? d.Namespace : SystemType(t) ? LibraryHome(t.Name, d.TypeParams.Count > 0) : "";
        // The outer types: the declaration's path less its namespace, and less
        // the program's home, which no name shows (TypeDecl.ProgramHome).
        string outer = TypeDecl.Unaside(d.Outer ?? "");
        if (outer == TypeDecl.ProgramHome) outer = "";
        if (space.Length > 0 && (outer == space || outer.StartsWith(space + ".", StringComparison.Ordinal)))
        {
            outer = outer.Length == space.Length ? "" : outer[(space.Length + 1)..];
        }
        else if (d.Namespace.Length > 0 && (outer == d.Namespace || outer.StartsWith(d.Namespace + ".", StringComparison.Ordinal)))
        {
            outer = outer.Length == d.Namespace.Length ? "" : outer[(d.Namespace.Length + 1)..];
        }
        string nested = outer.Length > 0 ? outer.Replace('.', '+') + "+" + t.Name : t.Name;
        return space.Length > 0 ? space + "." + nested : nested;
    }

    /// <summary>A template's path past its namespace (and the program's home): the types it is nested in, then itself.</summary>
    private static string[] NestedParts(string template, string space)
    {
        string path = TypeDecl.Unaside(template);
        if (space.Length > 0 && path.StartsWith(space + ".", StringComparison.Ordinal)) path = path[(space.Length + 1)..];
        if (path.StartsWith(TypeDecl.ProgramHome + ".", StringComparison.Ordinal)) path = path[(TypeDecl.ProgramHome.Length + 1)..];
        return path.Split('.');
    }

    /// <summary>
    /// A NESTED SPECIALISATION AS .NET'S FullName SPELLS IT: each type it is
    /// nested in, then itself, joined by `+`, each with the arity of the
    /// parameters it adds -- Dictionary`2+KeyCollection, Outer`1+Deeper`1+
    /// Deepest, Plain+InsideOf`1 -- where its arguments, the outer types'
    /// first, all follow the last (TypeDecl.OuterParams). A top-level one is
    /// its name and its arity: List`1.
    /// </summary>
    private string NestedHead(string[] parts, string space, int arity)
    {
        int[] own = new int[parts.Length];
        int total = arity;
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            string path = (space.Length > 0 ? space + "." : "") + string.Join(".", parts, 0, i + 1);
            int outer = i == 0 ? 0 : OuterParamsOf(path, total);
            own[i] = total - outer;
            total = outer;
        }
        return string.Join("+", parts.Select((part, i) => own[i] > 0 ? part + "`" + own[i] : part));
    }

    /// <summary>How many of a declared generic type's parameters its outer types give it; 0 where it is not found.</summary>
    private int OuterParamsOf(string path, int arity)
        => (_b.Types.TryGetValue(arity > 0 ? path + "`" + arity : path, out TypeSymbol? open) || _b.Types.TryGetValue(path, out open))
            && open.Decl is { } declared ? declared.OuterParams : 0;

    /// <summary>
    /// A tuple's name as .NET spells it: System.ValueTuple`2[[System.Int32,
    /// System.Private.CoreLib, ...],[...]], each item assembly-qualified, and
    /// past seven items ValueTuple`8 whose last is the rest, nested.
    /// </summary>
    private string TupleFullName(List<Type> items)
    {
        List<string> args = items.Take(7).Select(QualifiedName).ToList();
        if (items.Count > 7)
        {
            args.Add(TupleFullName(items.Skip(7).ToList()) + ", " + CoreLibrary);
        }
        return "System.ValueTuple`" + args.Count + "[" + string.Join(",", args.Select(a => "[" + a + "]")) + "]";
    }

    /// <summary>
    /// The namespace .NET has a type of the class library's in, where the
    /// library declares it without one: the collections and their interfaces
    /// in System.Collections.Generic, LINQ's own in System.Linq, BigInteger
    /// and its kin in System.Numerics, the rest in System -- what FullName and
    /// object.ToString say of them.
    /// </summary>
    private static string LibraryHome(string name) => LibraryHomes.TryGetValue(name, out string? home) ? home : "System";

    /// <summary>
    /// LibraryHome of a type declared with or without type parameters: the
    /// non-generic interfaces and collections of the generic ones' names are
    /// System.Collections' -- IEnumerable, ICollection, IList, Stack, Queue --
    /// as .NET has them, not System.Collections.Generic's.
    /// </summary>
    private static string LibraryHome(string name, bool generic)
        => !generic && name is "IEnumerable" or "IEnumerator" or "ICollection" or "IList" or "IComparer" or "IEqualityComparer"
            or "IDictionary" or "Stack" or "Queue" ? "System.Collections" : LibraryHome(name);

    /// <summary>The class library's global types not in System, by .NET's namespace for each (LibraryHome).</summary>
    private static readonly Dictionary<string, string> LibraryHomes = HomesOf(new (string, string)[]
    {
        ("System.Collections.Generic", "Comparer Dictionary EqualityComparer HashSet ICollection IComparer IDictionary IEnumerable IEnumerator "
            + "IEqualityComparer IList IReadOnlyCollection IReadOnlyDictionary IReadOnlyList IReadOnlySet ISet KeyValuePair List Queue SortedSet "
            + "Stack LinkedList LinkedListNode SortedDictionary SortedList PriorityQueue ReferenceEqualityComparer KeyNotFoundException"),
        ("System.Collections", "BitArray ArrayList Hashtable DictionaryEntry IDictionaryEnumerator"),
        ("System.Collections.Specialized", "StringCollection"),
        ("System.Linq", "IGrouping ILookup IOrderedEnumerable Lookup Grouping OrderedSequence Enumerable"),
        ("System.Numerics", "BigInteger Complex BitOperations"),
        ("System.Text", "StringBuilder Encoding UTF8Encoding ASCIIEncoding UnicodeEncoding UTF32Encoding Rune StringRuneEnumerator"),
        ("System.Text.RegularExpressions", "RegexOptions RegexParseError RegexParseException RegexMatchTimeoutException MatchEvaluator Capture "
            + "Group CaptureCollection GroupCollection Match MatchCollection Regex"),
        ("System.Threading.Tasks", "Parallel ParallelLoopResult Task TaskStatus TaskCompletionSource TaskCanceledException TaskFactory TaskCreationOptions "
            + "TaskContinuationOptions TaskScheduler ValueTask TaskAsyncEnumerableExtensions"),
        ("System.Threading", "CancellationTokenSource CancellationToken CancellationTokenRegistration Timeout Monitor ThreadPool "
            + "SynchronizationLockException Interlocked Volatile Thread Timer ITimer TimerCallback WaitCallback"),
        ("System.Runtime.CompilerServices", "TaskAwaiter ConfiguredTaskAwaitable YieldAwaitable RuntimeHelpers "
            + "ConfiguredCancelableAsyncEnumerable ConfiguredAsyncDisposable"),
        ("System.IO", "Path File Directory FileInfo DirectoryInfo FileSystemInfo Stream FileStream MemoryStream TextWriter TextReader "
            + "StreamWriter StreamReader FileMode FileAccess FileShare FileOptions SeekOrigin SearchOption FileAttributes DriveInfo DriveType "
            + "UnixFileMode NotifyFilters WatcherChangeTypes FileSystemEventHandler RenamedEventHandler ErrorEventHandler FileSystemEventArgs "
            + "RenamedEventArgs ErrorEventArgs WaitForChangedResult FileSystemWatcher"),
        ("System.IO.Compression", "CompressionMode CompressionLevel DeflateStream ZLibStream GZipStream"),
        ("System.IO.Hashing", "Crc32"),
        ("System.Formats.Tar", "TarEntryFormat TarEntryType TarEntry V7TarEntry PosixTarEntry UstarTarEntry PaxTarEntry GnuTarEntry TarReader "
            + "TarWriter TarFile"),
        ("System.Net.Sockets", "AddressFamily SocketType ProtocolType SelectMode SocketFlags SocketShutdown SocketError SocketException Socket "
            + "NetworkStream TcpClient TcpListener UdpClient"),
        ("System.Net", "IPAddress IPEndPoint IPHostEntry Dns"),
        ("System.Security.Cryptography", "RandomNumberGenerator CryptographicException HashAlgorithm SHA256 MD5 SHA1 SHA512 SHA384 "
            + "ICryptoTransform HashAlgorithmName KeyedHashAlgorithm HMAC HMACMD5 HMACSHA1 HMACSHA256 HMACSHA384 HMACSHA512 IncrementalHash "
            + "CryptoStreamMode CryptoStream DataProtectionScope ProtectedData"),
        ("System.ComponentModel", "Win32Exception"),
        ("System.Runtime.InteropServices", "Marshal CollectionsMarshal ExternalException PosixSignal PosixSignalContext PosixSignalRegistration"),
        ("System.Diagnostics", "ProcessStartInfo Process Stopwatch"),
        ("System.Globalization", "CultureInfo NumberStyles"),
        ("System.Buffers.Binary", "BinaryPrimitives"),
    });

    private static Dictionary<string, string> HomesOf((string Home, string Names)[] homes)
    {
        Dictionary<string, string> made = new(StringComparer.Ordinal);
        foreach ((string home, string names) in homes)
            foreach (string name in names.Split(' ', StringSplitOptions.RemoveEmptyEntries)) made[name] = home;
        return made;
    }

    /// <summary>The identity .NET's own types are qualified with.</summary>
    private const string CoreLibrary = "System.Private.CoreLib, Version=10.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e";

    /// <summary>
    /// A DESCRIPTOR'S NAME AS THE IMAGE KEEPS IT: its full name with each
    /// generic argument's assembly written short -- U+E000 for
    /// `, System.Private.CoreLib, Version=10.0.0.0, Culture=neutral,
    /// PublicKeyToken=7cec85d7bea7798e`, and U+E001 NAME U+E002 for `, NAME,
    /// Version=0.0.0.0, Culture=neutral, PublicKeyToken=null` -- spelt out
    /// again as it is read (String.TypeFullName). Written in full, those
    /// suffixes were half the NT module's text of names, half a megabyte
    /// resident, for names a program seldom asks for.
    /// </summary>
    private static string DescriptorName(string full)
    {
        if (full.IndexOf(", Version=", StringComparison.Ordinal) < 0) return full;
        string compact = full.Replace(", " + CoreLibrary, "\uE000", StringComparison.Ordinal);
        return OwnAssembly.Replace(compact, m => "\uE001" + m.Groups[1].Value + "\uE002");
    }

    private static readonly System.Text.RegularExpressions.Regex OwnAssembly =
        new(@", ([^,\[\]]+), Version=0\.0\.0\.0, Culture=neutral, PublicKeyToken=null", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>A type as a generic argument names it: its full name and its assembly's.</summary>
    private string QualifiedName(Type t)
    {
        bool own = t.Symbol is TypeSymbol named && !IsTupleShape(named) && !SystemType(named) && named.Decl is not null && !t.IsNullableValue;
        for (Type e = t; e.IsArray && e.Element is Type inner; e = inner)
        {
            own = inner.Symbol is TypeSymbol held && !IsTupleShape(held) && held.Decl is not null && !SystemType(held);
        }
        // The program's own types are in the one assembly the program is
        // (System.Reflection.Assembly): its image's name, version 0.0.0.0.
        string assembly = own ? AssemblyName + ", Version=0.0.0.0, Culture=neutral, PublicKeyToken=null" : CoreLibrary;
        return DotNetTypeName(t) + ", " + assembly;
    }

    /// <summary>A type's full name as .NET's Type.FullName spells it.</summary>
    private string DotNetTypeName(Type t)
    {
        if (t.IsArray && t.Element is Type element) return DotNetTypeName(element) + "[" + new string(',', Math.Max(0, t.ArrayRank - 1)) + "]";
        if (t.IsNullableValue) return "System.Nullable`1[[" + QualifiedName(t.Underlying) + "]]";
        if (t.Symbol is TypeSymbol named) return FullTypeName(named);
        return RuntimeName(t);
    }

    private static string DotNetName(string key)
    {
        if (key.EndsWith("[]", StringComparison.Ordinal)) return DotNetName(key[..^2]) + "[]";
        return key switch
        {
            "bool" => "System.Boolean", "byte" => "System.Byte", "sbyte" => "System.SByte",
            "short" => "System.Int16", "ushort" => "System.UInt16", "int" => "System.Int32",
            "uint" => "System.UInt32", "long" => "System.Int64", "ulong" => "System.UInt64",
            "nint" => "System.IntPtr", "nuint" => "System.UIntPtr", "float" => "System.Single",
            "double" => "System.Double", "char" => "System.Char", "string" => "System.String",
            "object" => "System.Object",
            _ => TypeDecl.Unaside(key),
        };
    }

    private static Type Unannotated(Type t)
    {
        if (t.IsNullableValue)
        {
            return t;
        }
        if (t.IsArray && t.Element is Type inner)
        {
            return Type.ArrayOf(Unannotated(inner));
        }
        return t.AsNonNullable();
    }

    /// <summary>
    /// The descriptor for arrays of one element type, and for strings. An
    /// array's vtable holds object's own virtuals and its sequence
    /// interfaces' slots (ArrayFaces); what matters most is that every array
    /// of bytes shares one, so `GetType` and the flags agree.
    /// </summary>
    /// <summary>A string's descriptor: a sequence of two-byte UTF-16 code units.</summary>
    private string StringDescriptor() => SequenceDescriptor("char", 2, isString: true);

    private string SequenceDescriptor(string element, int stride, bool isString, bool? elementsAreReferences = null, Type? elementType = null)
    {
        string key = (isString ? "string" : element) + ":" + stride;
        // WHETHER THE COLLECTOR READS THE ELEMENTS, the same answer from
        // every path that names the descriptor: an in-line struct's is
        // whether the struct holds a reference, whoever asks. Left to the
        // element's name when only `new` said otherwise, a `typeof(T[])` or a
        // cast seen first in one unit and a `new T[]` in another laid down
        // two descriptors the link could not take as one.
        if (elementsAreReferences is null && !isString && elementType is not null && InlineElement(elementType))
        {
            elementsAreReferences = InlineHasReferences(StructOf(elementType));
        }
        bool elemRefs = elementsAreReferences ?? (!isString && ElementNameIsReference(element));
        if (_sequenceDescriptors.TryGetValue(key, out string? sym))
        {
            return sym;
        }

        // ONE NAME FOR EACH KEY, AND NEVER ONE FOR TWO: the element as
        // written, every character but a letter or a digit spelt out
        // (SequenceName), and the stride, which the key holds too. Safe made
        // `_` of every one of them, so two tuples of arrays named alike --
        // `ValueTuple<int, int[]>` and its kin -- were one symbol with two
        // descriptors, and the compiler's own late units (tuples of int
        // arrays throughout) failed "an item with the same key".
        sym = "q_" + (isString ? "string" : "array_" + SequenceName(element) + "_" + stride);
        // Named before it is built: a string's slots are routines that write
        // string literals, each of which asks for this descriptor.
        _sequenceDescriptors[key] = sym;

        // AN ARRAY IS AN OBJECT, and answers object's virtuals: `o.ToString()`
        // on an array held as object, and the "Unable to cast" message a
        // failed cast builds from it, read these slots. With no vtable they
        // read whatever data followed the descriptor and jumped there. A
        // string's own methods are reached by name, never through here.
        int slots = isString ? 0 : Math.Max(Math.Max(_b.ToStringSlot, _b.CompareSlot), Math.Max(_b.EqualsSlot, _b.HashSlot)) + 1;
        // AN ARRAY IS ITS SEQUENCE INTERFACES (ArrayFaces): their slots filled
        // here, by the element, the same in every unit.
        List<(int Slot, string Target)> arrayFaces = isString || elementType is null || elementType.IsPointer || elementType.IsError ? new()
            : ArrayFaceSlots(Unannotated(elementType), sym);
        foreach (var (faceSlot, _) in arrayFaces) slots = Math.Max(slots, faceSlot + 1);
        // A STRING'S SYSTEM INTERFACES (BoxedFaces): IComparable,
        // IComparable<string> and IEquatable<string>, in their families'
        // slots, the same in every unit -- `IComparable s = "a"` called
        // through.
        // And object's own slots, for a string held as one of those: the
        // key routines, which ask a string as text and never through here.
        List<(int Slot, string Target)> stringFaces = isString ? StringFaceSlots() : new();
        if (stringFaces.Count > 0)
        {
            stringFaces.Add((_b.ToStringSlot, StringItself()));
            stringFaces.Add((_b.EqualsSlot, KeyEqualsStub(table: false)));
            stringFaces.Add((_b.HashSlot, KeyHashStub()));
            stringFaces.Add((_b.CompareSlot, KeyCompareStub()));
        }
        foreach (var (faceSlot, _) in stringFaces) slots = Math.Max(slots, faceSlot + 1);
        byte[] d = DescriptorBlock(slots);
        HeadInt(d, DescSize, stride);
        HeadInt(d, DescDepth, -1);
        HeadInt(d, DescFlags, isString ? 3 : 1 | (elementType is not null && ReferenceElements(Unannotated(elementType)) ? TypeFlagReferenceElements : 0));
        HeadInt(d, DescPayload, _t.ArrayHeaderBytes);
        HeadInt(d, DescGcFlags, elemRefs ? GcElementsAreReferences : 0);

        // Structural, and shared with the library when it has one: `x is
        // byte[]` compares descriptor addresses, so two copies of an array's
        // descriptor would be two types.
        DataItem item = new(sym, d) { ReadOnly = true, Metadata = true, Descriptor = true, Align = 8, FromLibrary = true, Coalescible = true };
        _m.Data.Add(item);
        HeadRef(item, DescName, InternNameBytes(isString ? "System.String"
            : elementType?.AsNonNullable().Symbol is TypeSymbol shaped && (shaped.Kind == TypeKind.Struct && IsTupleShape(shaped) || shaped.Decl is { Specialised: true })
                ? DescriptorName(DotNetTypeName(elementType.AsNonNullable()) + "[]")
            : DotNetName(element) + "[]"));
        // ITS ELEMENT'S TYPE, EXACTLY: what typeof(element) is -- object's
        // own descriptor, a value type's box (typeof's identity), T?'s
        // Nullable -- as NativeAOT's array MethodTable names its element
        // (RelatedParameterType). What Type.GetElementType answers, what
        // Array.Copy decides by before the first element (CanAssignArrayType),
        // and what covariance tests (Runtime.ArrayStoreCheck, ArrayOf,
        // ElementFits), which tell a reference element from a value one by the
        // element's own value flag (TypeValueFlag). None only for a pointer
        // element and a type parameter no copy has fixed.
        if (!isString && elementType is not null && ElementIdentity(Unannotated(elementType)) is string elementDesc)
        {
            HeadRef(item, DescElement, elementDesc, DataField.Identity);
        }

        // NO INTERFACE LIST (word 4 null), which every reader takes for an
        // empty one, so `is` and `as` against an interface answer no for a
        // sequence. An array's sequence interfaces are answered by its slots
        // and asked of its element (ArrayFaces), never listed.
        foreach (var (faceSlot, target) in stringFaces) item.Relocs.Add(SlotReloc(SlotOffset(faceSlot), target));
        if (slots > 0 && !isString)
        {
            item.Relocs.Add(SlotReloc(SlotOffset(_b.ToStringSlot), ObjectToStringStub()));
            item.Relocs.Add(SlotReloc(SlotOffset(_b.EqualsSlot), ObjectEqualsStub()));
            item.Relocs.Add(SlotReloc(SlotOffset(_b.HashSlot), ObjectHashStub()));
            item.Relocs.Add(SlotReloc(SlotOffset(_b.CompareSlot), ObjectCompareStub()));
        }
        foreach (var (faceSlot, target) in arrayFaces) item.Relocs.Add(SlotReloc(SlotOffset(faceSlot), target));
        return sym;
    }

    /// <summary>
    /// The descriptor of a primitive: int, bool, char and the rest.
    ///
    /// A primitive has no vtable and nothing to dispatch, but a descriptor
    /// is what a TYPE'S IDENTITY is here -- `typeof(int) == typeof(int)`
    /// compares two addresses -- so it needs one, and every unit must agree
    /// on it. Coalescible and marked as the library's for exactly that
    /// reason: two copies would be two types, and `typeof(int)` in a program
    /// would not equal `typeof(int)` in the library it links.
    ///
    /// The name is the one .NET answers, because that is what `Type.Name`
    /// means: `typeof(int).Name` is "Int32" and has been since 2002.
    /// </summary>
    private string PrimitiveDescriptor(Prim prim)
    {
        string named = PrimitiveName(prim);

        if (prim == Prim.String)
        {
            return StringDescriptor();
        }

        // `typeof(object)` is what `new object().GetType()` reads.
        if (prim == Prim.Any)
        {
            return ObjectDescriptor();
        }

        // A VALUE'S TYPE IS ITS BOX'S, which is what GetType() on one reads:
        // `((object)5).GetType() == typeof(int)` holds, as it does in .NET,
        // only if the two are one descriptor.
        Type primitive = Type.Plain(null, prim);
        if (Boxable(primitive))
        {
            return BoxDescriptor(primitive);
        }

        if (_primitiveDescriptors.TryGetValue(prim, out string? sym))
        {
            return sym;
        }

        sym = "v_" + Safe(named);
        _primitiveDescriptors[prim] = sym;

        byte[] d = DescriptorBlock(0);
        HeadInt(d, DescSize, PrimitiveBytes(prim));
        HeadInt(d, DescDepth, -1);

        DataItem item = new(sym, d) { ReadOnly = true, Metadata = true, Descriptor = true, Align = 8, FromLibrary = true, Coalescible = true };

        _m.Data.Add(item);
        HeadRef(item, DescName, InternNameBytes("System." + named));
        return sym;
    }

    private readonly Dictionary<Prim, string> _primitiveDescriptors = new();

    /// <summary>
    /// The descriptor `typeof(T?)` is: .NET's Nullable`1 of T, a type of its
    /// own -- not T's, though a boxed T? is T's box -- named as .NET names
    /// it (System.Nullable`1[[System.Int32, System.Private.CoreLib, ...]]),
    /// a value type by its flags, and with T's own descriptor in its element
    /// word, which Nullable.GetUnderlyingType reads at run time (flagged
    /// TypeFlagNullable, since a class's word there is its type context).
    /// Coalescible and the library's, as a primitive's: every unit's
    /// typeof(int?) is one address.
    /// </summary>
    private string NullableDescriptor(Type underlying)
    {
        underlying = underlying.AsNonNullable();
        string key = BoxKey(underlying);
        if (_nullableDescriptors.TryGetValue(key, out string? sym)) return sym;
        sym = "vn_" + Safe(key);
        _nullableDescriptors[key] = sym;

        byte[] d = DescriptorBlock(0);
        HeadInt(d, DescSize, _t.WordSize);
        HeadInt(d, DescDepth, -1);
        HeadInt(d, DescFlags, TypeFlagValue | TypeFlagNullable);
        DataItem item = new(sym, d) { ReadOnly = true, Metadata = true, Descriptor = true, Align = 8, FromLibrary = true, Coalescible = true };
        _m.Data.Add(item);
        HeadRef(item, DescName, InternNameBytes(DescriptorName(DotNetTypeName(underlying.AsNullable()))));
        // T's own: what typeof(T) is.
        string underlyingDescriptor = underlying.Symbol is { Kind: TypeKind.Enum or TypeKind.Struct } valueType
            ? BoxDescriptor(Type.Plain(valueType, Prim.Void)) : PrimitiveDescriptor(underlying.Prim);
        HeadRef(item, DescElement, underlyingDescriptor, DataField.Identity);
        return sym;
    }

    private readonly Dictionary<string, string> _nullableDescriptors = new(StringComparer.Ordinal);

    private static string PrimitiveName(Prim prim) => prim switch
    {
        Prim.Bool => "Boolean",
        Prim.I8 => "SByte",
        Prim.I16 => "Int16",
        Prim.I32 => "Int32",
        Prim.I64 => "Int64",
        Prim.U8 => "Byte",
        Prim.U16 => "UInt16",
        Prim.U32 => "UInt32",
        Prim.U64 => "UInt64",
        Prim.NInt => "IntPtr",
        Prim.NUInt => "UIntPtr",
        Prim.F32 => "Single",
        Prim.F64 => "Double",
        Prim.Char => "Char",
        Prim.Void => "Void",
        Prim.Any => "Object",
        Prim.Type => "Type",
        _ => "String",
    };

    private int PrimitiveBytes(Prim prim) => prim switch
    {
        Prim.Bool or Prim.I8 or Prim.U8 => 1,
        Prim.I16 or Prim.U16 or Prim.Char => 2,
        Prim.I32 or Prim.U32 or Prim.F32 => 4,
        Prim.I64 or Prim.U64 or Prim.F64 => 8,
        _ => _t.WordSize,
    };

    /// <summary>
    /// Whether an array of elements spelled this way holds references.
    ///
    /// INTERIM, and by name rather than by type: the one place that creates
    /// an array descriptor lives in Lowering.Expr and passes the element's
    /// printed name, not its Type. The names are the binder's own, so a
    /// class, a struct, a string, an array-of-array and a nullable cell are
    /// all recognisable; when that call site is taught to pass the Type this
    /// goes away and the explicit argument takes over.
    /// </summary>
    private static readonly HashSet<string> Primitives = new(StringComparer.Ordinal)
    {
        "bool", "sbyte", "byte", "short", "ushort", "int", "uint", "long", "ulong",
        "nint", "nuint", "float", "double", "char", "void",
    };

    private bool ElementNameIsReference(string element)
    {
        if (element.EndsWith("[]", StringComparison.Ordinal) || element.EndsWith("?", StringComparison.Ordinal))
        {
            return true;
        }
        if (element.EndsWith("*", StringComparison.Ordinal))
        {
            return false;       // a raw pointer is not the collector's
        }
        if (_b.Types.TryGetValue(element, out TypeSymbol? sym))
        {
            return sym.Kind is TypeKind.Class or TypeKind.Interface or TypeKind.Struct;
        }
        // Anything not a primitive and not a type this program declared --
        // a generic instantiation, whose printed name is not a dictionary
        // key -- is assumed to be a reference. Missing a root is the one
        // error a moving collector cannot survive; an extra one costs a
        // check that fails.
        return !Primitives.Contains(element);
    }

    /// <summary>
    /// An element's name as a symbol, one-to-one: an ASCII letter or digit as
    /// it is, `_` as `__`, any other ASCII character as `_` and its two hex
    /// digits, and anything past ASCII as `_u` and its four.
    /// </summary>
    private static string SequenceName(string s)
    {
        const string hex = "0123456789abcdef";
        StringBuilder sb = new();
        foreach (char c in s)
        {
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9') sb.Append(c);
            else if (c == '_') sb.Append("__");
            else if (c < 128) sb.Append('_').Append(hex[c >> 4]).Append(hex[c & 15]);
            else sb.Append("_u").Append(hex[c >> 12]).Append(hex[(c >> 8) & 15]).Append(hex[(c >> 4) & 15]).Append(hex[c & 15]);
        }
        return sb.ToString();
    }

    private static string Safe(string s)
    {
        StringBuilder sb = new();
        foreach (char c in s)
        {
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        }
        return sb.ToString();
    }

    /// <summary>The symbol of a type's descriptor; the vtable follows it at DescriptorBytes.</summary>
    /// <summary>
    /// WHAT A SHARED GENERIC COPY'S TYPE ARGUMENTS ARE, for an object of this
    /// class (ICanonSlot): word DescTypeContext of its descriptor, a table by
    /// depth in its class chain -- an ancestor's shared code reads the entry
    /// at its own depth, which is the same for every instantiation of it --
    /// and at each depth that is a shared copy, a count of the entries, then
    /// two for each of its type parameters -- the argument's descriptor and
    /// its array's -- and one for each class its shared code makes over them
    /// (TypeDecl.CanonMade), 0 where that one did not resolve. The
    /// canonical copy's own objects answer object. Null for a class with no
    /// shared copy, identified class or rectangular array's class in its
    /// chain, whose word stays zero and is never read.
    /// </summary>
    private Dictionary<(string, int), ClosureInfo>? _canonLambdas;

    /// <summary>A canonical copy's lambda's closure, by its place among the copy's (LambdaExpr.CanonOrdinal): its key the copy's, then ".Lambda$" -- a nested one's the enclosing closures' after.</summary>
    private ClosureInfo? LambdaOf(TypeSymbol home, int ordinal)
    {
        if (_canonLambdas is null)
        {
            _canonLambdas = new();
            foreach ((LambdaExpr lam, ClosureInfo info) in _b.Closures)
            {
                if (lam.CanonOrdinal < 0 || lam.CanonFace is null) continue;
                int dot = info.Type.Key.IndexOf(".Lambda$", StringComparison.Ordinal);
                if (dot > 0) _canonLambdas.TryAdd((info.Type.Key[..dot], lam.CanonOrdinal), info);
            }
        }
        return _canonLambdas.TryGetValue((home.Key, ordinal), out ClosureInfo? found) ? found : null;
    }

    /// <summary>Whether every function the unit lowers is lowered: nothing required after it would be.</summary>
    private bool _workDrained;

    private string? TypeContext(TypeSymbol t, List<TypeSymbol> chain)
    {
        if (!chain.Any(SharedContext) && !chain.Any(ClassIdentified) && !chain.Any(c => RectangularRank(c) > 0))
        {
            return null;
        }
        // 32-bit words (DescriptorLayout): a reference per depth (a same
        // field, null where that depth has no table), each table a count and
        // its entries, identity fields, 0 where nothing resolved -- each
        // entry measured from its own word (ArgumentTable).
        const int w = DescriptorLayout.WordBytes;
        DataItem context = TableItem("tc_" + TypeKey(t), new byte[chain.Count * w]);
        for (int d = 0; d < chain.Count; d++)
        {
            // AFTER THE ENTRIES, THE CLASS'S IDENTITY RECORD (ShapeRecord) at
            // every depth that is a generic class over references: what a
            // shared method copy's `x is Box<U>` asks of the ancestor at
            // Box's depth when only the call knew U (Runtime.ShapedAs, its
            // class form). A depth that is no shared copy has no entries.
            // Named "k_", no descriptor's prefix: named "t_", the link indexed
            // the record as one more class (VirtualTargets.IsDescriptor).
            // A RECTANGULAR ARRAY'S CLASS has one whatever its element, for
            // Type.GetElementType (Runtime.TypeArrayElement).
            string? identity = ClassIdentified(chain[d]) || RectangularRank(chain[d]) > 0 ? ShapeRecord(chain[d], "k_" + ClassDescriptor(chain[d])[2..]) : null;
            if (!SharedContext(chain[d]))
            {
                if (identity is not null)
                {
                    DataItem bare = ArgumentTable("ta_" + TypeKey(t) + "$" + d, new byte[2 * w]);
                    bare.Relocs.Add(new DataReloc(w, identity, 0, DataField.Identity));
                    _m.Data.Add(bare);
                    context.Relocs.Add(new DataReloc(d * w, bare.Name, 0, DataField.Same));
                }
                continue;
            }
            List<Type> args = SharedArguments(chain[d]);
            List<TypeSymbol?> made = chain[d].CanonMadeTypes;
            int entries = 2 * args.Count + made.Count;
            byte[] words = new byte[(2 + entries) * w];
            Put32(words, 0, entries);
            DataItem table = ArgumentTable("ta_" + TypeKey(t) + "$" + d, words);
            if (identity is not null) table.Relocs.Add(new DataReloc((1 + entries) * w, identity, 0, DataField.Identity));
            for (int i = 0; i < args.Count; i++)
            {
                table.Relocs.Add(new DataReloc((1 + 2 * i) * w, ArgumentDescriptor(args[i]), 0, DataField.Identity));
                table.Relocs.Add(new DataReloc((2 + 2 * i) * w,
                    SequenceDescriptor(ElementKey(args[i]), ElementStride(args[i]), isString: false, elementType: args[i]), 0, DataField.Identity));
            }
            List<TypeRef>? written = chain[d].Decl?.CanonMade;
            for (int k = 0; k < made.Count; k++)
            {
                // A LAMBDA'S CLOSURE AS THIS INSTANTIATION'S (LambdaExpr.CanonFace):
                // a variant listing its delegate over the arguments; for one that
                // captures nothing, the variant's static object.
                if (written is not null && k < written.Count && written[k].MadeFor is string lambdaFor && lambdaFor.StartsWith("lambda:", StringComparison.Ordinal))
                {
                    if (!_workDrained && !CanonicalCopy(chain[d]) && made[k] is { Kind: TypeKind.Interface } face
                        && chain[d].Decl?.Canon is string lambdaCanon && _b.Types.TryGetValue(lambdaCanon, out TypeSymbol? lambdaHome)
                        && int.TryParse(lambdaFor.AsSpan("lambda:".Length), out int ordinal)
                        && LambdaOf(lambdaHome, ordinal) is ClosureInfo closure)
                    {
                        TypeSymbol variant = Variant(closure.Type, new[] { face });
                        table.Relocs.Add(new DataReloc((1 + 2 * args.Count + k) * w,
                            closure.Captures.Count == 0 ? StaticClosure(variant) : ClassDescriptor(variant), 0, DataField.Identity));
                    }
                    continue;
                }
                // A SHARED METHOD COPY'S MACHINE AS THIS INSTANTIATION'S
                // (MethodDecl.MachineNeed): the copy named by its owner's key
                // and its name ("copy:Owner::Name"), its variant over the face.
                if (written is not null && k < written.Count && written[k].MadeFor is string copyFor && copyFor.StartsWith("copy", StringComparison.Ordinal))
                {
                    if (!CanonicalCopy(chain[d]) && made[k] is { Kind: TypeKind.Interface } face && copyFor.StartsWith("copy:", StringComparison.Ordinal)
                        && copyFor.IndexOf("::", StringComparison.Ordinal) is int split and > 5
                        && _b.Types.Values.FirstOrDefault(t => t.Key == copyFor[5..split]) is { } owner
                        && owner.Methods.FirstOrDefault(x => x.Name == copyFor[(split + 2)..]) is { Decl: MethodDecl copyDecl } copy
                        && copyDecl.MachineNeed >= 0
                        && MachineVariant(copy, copyDecl, face) is string variant)
                        table.Relocs.Add(new DataReloc((1 + 2 * args.Count + k) * w, variant, 0, DataField.Identity));
                    continue;
                }
                // AN ITERATOR'S MACHINE AS THIS INSTANTIATION'S (MachineVariant):
                // the canonical copy's own table holds 0, its machine as it is.
                if (written is not null && k < written.Count && written[k].MadeFor is string madeFor && madeFor.StartsWith("iter:", StringComparison.Ordinal))
                {
                    if (!CanonicalCopy(chain[d]) && made[k] is { Kind: TypeKind.Interface } face
                        && chain[d].Decl?.Canon is string canonName && _b.Types.TryGetValue(canonName, out TypeSymbol? canonical)
                        && canonical.Methods.FirstOrDefault(x => x.Decl is MethodDecl { CanonMachineSlot: var s } && s == 2 * args.Count + k) is { Decl: MethodDecl iterating } maker
                        && MachineVariant(maker, iterating, face) is string variant)
                        table.Relocs.Add(new DataReloc((1 + 2 * args.Count + k) * w, variant, 0, DataField.Identity));
                    continue;
                }
                // An array the shared code makes or tests for (Monomorphiser.
                // CanonTested, a dictionary's need): that array's descriptor,
                // of whatever element -- string[], T[][] -- as typeof names it.
                if (written is not null && k < written.Count && written[k].ArrayRank >= 1)
                {
                    if (k < chain[d].CanonMadeElements.Count && chain[d].CanonMadeElements[k] is Type of)
                    {
                        table.Relocs.Add(new DataReloc((1 + 2 * args.Count + k) * w,
                            SequenceDescriptor(ElementKey(of), ElementStride(of), isString: false, elementType: of), 0, DataField.Identity));
                    }
                    continue;
                }
                // A STATIC FIELD OR PROPERTY OF A TYPE COPIED PER ARGUMENT
                // (Monomorphiser.CanonStaticField), its bases' too: this
                // instantiation's table for it (StaticFieldTable,
                // StaticProperty). The canonical copy's own holds 0, and its
                // code reads the field it names.
                if (written is not null && k < written.Count && written[k].MadeFor is string staticFor && staticFor.StartsWith("static:", StringComparison.Ordinal))
                {
                    // A static property's: its accessors' table.
                    if (!CanonicalCopy(chain[d]) && made[k] is { Kind: TypeKind.Class or TypeKind.Struct } holder
                        && (holder.FindField(staticFor["static:".Length..]) is FieldSymbol { Static: true } field
                            ? StaticFieldTable(field)
                            : StaticProperty(holder, staticFor["static:".Length..])) is string accessor)
                        table.Relocs.Add(new DataReloc((1 + 2 * args.Count + k) * w, accessor, 0, DataField.Identity));
                    continue;
                }
                // A STATIC METHOD OF ONE (Monomorphiser.CanonStaticCall): this
                // instantiation's table of its static methods by the name.
                if (written is not null && k < written.Count && written[k].MadeFor is string callFor && callFor.StartsWith("call:", StringComparison.Ordinal))
                {
                    if (!CanonicalCopy(chain[d]) && made[k] is { Kind: TypeKind.Class or TypeKind.Struct } holder
                        && StaticOverloads(holder, callFor["call:".Length..]) is string overloads)
                        table.Relocs.Add(new DataReloc((1 + 2 * args.Count + k) * w, overloads, 0, DataField.Identity));
                    continue;
                }
                // A shared class's static's context (Monomorphiser.CanonContextCall):
                // this instantiation's token.
                if (made[k] is { Kind: TypeKind.Class or TypeKind.Struct } held && written is not null && k < written.Count && written[k].MadeFor == "context")
                {
                    table.Relocs.Add(new DataReloc((1 + 2 * args.Count + k) * w, ContextToken(held), 0, DataField.Identity));
                }
                else if (made[k] is { Kind: TypeKind.Class } cls)
                {
                    table.Relocs.Add(new DataReloc((1 + 2 * args.Count + k) * w, ClassDescriptor(cls), 0, DataField.Identity));
                }
                // An interface the shared code tests or casts to over its
                // parameters (Monomorphiser.CanonTested): this instantiation's.
                else if (made[k] is { Kind: TypeKind.Interface } face)
                {
                    table.Relocs.Add(new DataReloc((1 + 2 * args.Count + k) * w, InterfaceDescriptor(face), 0, DataField.Identity));
                }
                // A STRUCT made over them (KeyValuePair<V, K>, a shared method
                // copy's need or hidden argument): its box's descriptor, which
                // is what typeof names a struct by. The canonical copy's own
                // holds 0, its own as it is.
                else if (made[k] is { Kind: TypeKind.Struct } value && !CanonicalCopy(chain[d]) && !value.Name.StartsWith(TypeRef.Tuple + "$", StringComparison.Ordinal))
                {
                    table.Relocs.Add(new DataReloc((1 + 2 * args.Count + k) * w, BoxDescriptor(Type.Plain(value, Prim.Void)), 0, DataField.Identity));
                }
            }
            _m.Data.Add(table);
            context.Relocs.Add(new DataReloc(d * w, table.Name, 0, DataField.Same));
        }
        _m.Data.Add(context);
        return context.Name;
    }

    /// <summary>
    /// Whether a class has an identity record in its type context (TypeContext):
    /// a generic class's instantiation over arguments a shape names (a
    /// reference, a number's or an enum's box) -- what a shared method
    /// copy's type argument can be -- with no more arguments than a record
    /// holds. A rectangular array's class has one too, whatever its element
    /// (TypeContext, RectangularRank).
    /// </summary>
    private static bool ClassIdentified(TypeSymbol s)
        => s.Kind == TypeKind.Class && s.Decl is { Specialised: true, Template: not null } d && d.TemplateArgs.Count > 0
        && d.TemplateArgs.Count <= CanonShape.MostArguments && s.TemplateArgTypes.Count == d.TemplateArgs.Count
        && s.TemplateArgTypes.All(ShapeIdentifiable) && CanonShape.FamilyOf(s) is not null;

    /// <summary>Whether a class runs a canonical copy's code: that copy, or an instantiation sharing it.</summary>
    private static bool SharedCopy(TypeSymbol s)
        => s.Kind == TypeKind.Class && s.Decl is { Specialised: true } d
        && (d.Canon is not null || CanonicalCopy(s));

    /// <summary>Whether a struct runs a canonical copy's code, its members handed a context (Binder.StructContext).</summary>
    private static bool SharedStruct(TypeSymbol s)
        => s.Kind == TypeKind.Struct && s.Decl is { Specialised: true } d
        && (d.Canon is not null || CanonicalCopy(s));

    /// <summary>Whose code reads a type context: a shared class's, through its objects, or a shared struct's, through the context its members are handed.</summary>
    private static bool SharedContext(TypeSymbol s) => SharedCopy(s) || SharedStruct(s);

    /// <summary>Where a type context holds a type's table: a class's at its depth, a struct's (a box's) first.</summary>
    private static int ContextDepth(TypeSymbol s) => s.Kind == TypeKind.Struct ? 0 : s.Depth;

    /// <summary>A shared struct member's (Binder.StructContext).</summary>
    private static bool StructContext(MethodSymbol m) => Binder.StructContext(m);

    /// <summary>Whether a method's body is handed a context first, under its own label (BodyLabel): a context static's, a shared struct member's.</summary>
    private static bool TakesContext(MethodSymbol m) => ContextStatic(m) || StructContext(m);

    /// <summary>
    /// What this code reads its type context through: a shared struct
    /// member's context, else its `this` where it has one.
    /// </summary>
    private VReg? ContextSelf => _structContext ?? (_method is { } running && HasThis(running) ? _this : null);

    /// <summary>
    /// A STATIC MEMBER OF A CANONICAL CLASS COPY, but a constructor or an
    /// async method (Binder.ContextStatic): its body -- an iterator's
    /// kickoff, which keeps it as its machine's receiver -- takes
    /// its instantiation's context as a hidden `this`, first, under its own
    /// label (BodyLabel); its C# label is a stub handing it the canonical
    /// copy's (ContextStub).
    /// </summary>
    private static bool ContextStatic(MethodSymbol m)
        => Binder.ContextStatic(m);

    /// <summary>Whether a method's body has a `this`: an instance method's, or a context static's.</summary>
    private static bool HasThis(MethodSymbol m) => !m.Static || ContextStatic(m);

    /// <summary>A context static's body, under a family of labels no other has.</summary>
    private string BodyLabel(MethodSymbol m) => "mx_" + Label(m)[2..];

    private readonly HashSet<string> _contextTokens = new(StringComparer.Ordinal);

    /// <summary>
    /// AN INSTANTIATION'S CONTEXT AS AN OBJECT a context static is handed:
    /// a header whose first word is the class's methods, as an object of it
    /// has -- read only, the same in every unit.
    /// </summary>
    private string ContextToken(TypeSymbol t)
    {
        string sym = "tk_" + TypeKey(t);
        if (!_contextTokens.Add(sym)) return sym;
        DataItem item = new(sym, new byte[_t.ObjectHeaderBytes]) { Align = _t.WordSize, ReadOnly = true, Coalescible = true, NoReferences = true };
        // A STRUCT'S IS ITS BOX'S (StructContext): the first word a box of it has.
        item.Relocs.Add(new DataReloc(0, t.Kind == TypeKind.Struct ? BoxDescriptor(Type.Plain(t, Prim.Void)) : ClassDescriptor(t), _t.DescriptorBytes));
        _m.Data.Add(item);
        return sym;
    }

    /// <summary>Whether a class's objects are delegates: it implements a delegate type, being none.</summary>
    private static bool DelegateObject(TypeSymbol t)
    {
        if (t.Decl?.IsDelegate == true) return false;
        for (TypeSymbol? c = t; c is not null; c = c.Base)
            foreach (TypeSymbol face in c.Interfaces)
                if (face.Decl?.IsDelegate == true) return true;
        return false;
    }

    /// <summary>Whether a class is a multicast delegate's (Parser's __Multicast), its Items first behind the header.</summary>
    private bool MulticastObject(TypeSymbol t)
        => DelegateObject(t) && t.Interfaces.Any(i => i.Name == "IMulticastDelegate")
        && t.FindField("Items") is { Static: false } items && items.Offset == _t.ObjectHeaderBytes;

    private static bool CanonicalCopy(TypeSymbol s)
        => s.Decl is { Specialised: true, Template: string template } d && d.TemplateArgs.Count > 0
        && Monomorphiser.CanonNameOf(template, d.TemplateArgs.Count) == s.Name;

    /// <summary>A shared copy's type arguments as their descriptors are named: object for the canonical copy's own, and for any not resolved.</summary>
    private static List<Type> SharedArguments(TypeSymbol s)
    {
        int count = s.Decl!.TemplateArgs.Count;
        List<Type> args = new(count);
        for (int i = 0; i < count; i++)
        {
            Type? a = !CanonicalCopy(s) && s.TemplateArgTypes.Count == count ? s.TemplateArgTypes[i] : null;
            args.Add(a is not null && !a.IsError && a.ParamName is null && !IsStructValue(a) && !MentionsCanon(a) ? a : Type.Any);
        }
        return args;
    }

    /// <summary>
    /// Whether a type is, or is made of, a shared copy's own word: an
    /// instantiation a canonical body names over __canon -- Lookup's
    /// `Dictionary&lt;K, Grouping&lt;K, T&gt;&gt;` -- whose argument is no type an
    /// object has. Its entry is object's, as every one was before: arrays of
    /// Grouping$__canon$__canon refused the Grouping&lt;string, Guard&gt; stored in them.
    /// </summary>
    private static bool MentionsCanon(Type a)
        => a.IsArray && a.Element is Type element ? MentionsCanon(element)
         : a.Symbol is TypeSymbol s && (s.Name.Contains(Monomorphiser.CanonName, StringComparison.Ordinal)
            || s.TemplateArgTypes.Any(MentionsCanon));

    /// <summary>The descriptor `typeof` and GetType() give for a reference type argument.</summary>
    private string ArgumentDescriptor(Type a)
    {
        if (a.IsArray && a.Element is Type element)
        {
            return SequenceDescriptor(ElementKey(element), ElementStride(element), isString: false, elementType: element);
        }
        if (a.Symbol is TypeSymbol s && s.Kind is TypeKind.Class or TypeKind.Interface)
        {
            return DescriptorOf(s);
        }
        return PrimitiveDescriptor(a.Prim == Prim.String ? Prim.String : Prim.Any);
    }

    /// <summary>
    /// The descriptor a virtual call names as its receiver's type
    /// (Instr.DispatchType), a name the escape analysis reads: object's is
    /// ObjectDispatch, the runtime's own, named and never laid down here --
    /// asked of DescriptorOf, a unit calling a method object declares (a
    /// delegate's Equals) defined a second t_object.
    /// </summary>
    // ValueType AND Enum TOO: what answers through either is a box, which no
    // class derives from them in the class hierarchy (BoxBases).
    private string DispatchName(TypeSymbol t) => "t_" + TypeKey(t) == ObjectDispatch || t.IsBoxBase ? ObjectDispatch : DescriptorOf(t);

    private string DescriptorOf(TypeSymbol t)
        => t.Kind == TypeKind.Interface ? InterfaceDescriptor(t)
         // A STRUCT'S OR AN ENUM'S TYPE IS ITS BOX'S, which is what an object
         // holding one has: a class's descriptor made for one named members
         // only a class has.
         : ClassDescriptor(t);

    /// <summary>The address an object's first word holds: the vtable, just past the descriptor.</summary>
    private SymOperand VtableOf(TypeSymbol t) => new(ClassDescriptor(t), _t.DescriptorBytes);

    private string InterfaceDescriptor(TypeSymbol t)
    {
        if (_interfaceDescriptors.TryGetValue(t, out string? sym))
        {
            return sym;
        }

        sym = "i_" + TypeKey(t);
        _interfaceDescriptors[t] = sym;
        RecordSlots(t, sym);

        if (t.Decl?.Elsewhere == true)
        {
            // The shared object that holds the type holds its descriptor,
            // and the descriptor's ADDRESS is the type's identity: a second
            // copy here would be a second type.
            return sym;
        }

        byte[] d = DescriptorBlock(0);
        HeadInt(d, DescDepth, -1);
        int face = BoxedFaceFlags(t, out string? faceOf);
        // ONE AN ARRAY OR ITS WALKER IS (ArrayFaces), and over what: the array
        // of its argument, which Runtime.DescribedAs asks the object to be.
        if (AnsweredByArrays(t))
        {
            face |= ArrayFaceOf(t) == ArrayFace.Walker ? TypeFlagWalkerFace : TypeFlagArrayFace;
            if (ArrayFaceElement(t) is Type elements)
            {
                faceOf = SequenceDescriptor(ElementKey(elements), ElementStride(elements), isString: false, elementType: elements);
            }
        }
        HeadInt(d, DescFlags, TypeFlagInterface | face | (t.Decl?.IsDelegate == true ? TypeFlagDelegate : 0));

        DataItem item = new(sym, d) { ReadOnly = true, Metadata = true, Descriptor = true, Align = 8, FromLibrary = IsLibrary(t), SystemCode = SystemCode(t), SourcePath = SourcePathOf(t), Coalescible = t.Decl?.Specialised == true };
        _m.Data.Add(item);
        HeadRef(item, DescName, InternNameBytes(DescriptorName(FullTypeName(t))));
        if (faceOf is not null) HeadRef(item, DescElement, faceOf, DataField.Identity);
        if (ShapeRecord(t, sym) is string record) HeadRef(item, DescShape, record);

        // THE INTERFACES IT EXTENDS, as a class's descriptor lists the ones it
        // implements: an IList<T> is an ICollection<T> and an IEnumerable<T>,
        // which Runtime.DescribedAs asks of an interface met as a type
        // argument (a Func<IList<int>> is a Func<IEnumerable<int>>) or as an
        // array's element (an IList<int>[] is an IEnumerable<int>[]).
        List<TypeSymbol> bases = new();
        foreach (TypeSymbol parent in t.Interfaces) AddInterfaceClosure(parent, bases);
        bases.Remove(t);
        if (bases.Count > 0)
        {
            foreach (TypeSymbol extended in bases) InterfaceDescriptor(extended);
            WriteInterfaces(item, "f_" + TypeKey(t), bases.Select(InterfaceDescriptor).ToList());
        }

        if (VarianceRecord(t) is string variance)
        {
            HeadRef(item, DescVariance, variance);
        }
        // Built, its members declared: its slots recorded, where they were
        // pending when it was named (RecordSlots).
        RecordSlots(t, sym);
        return sym;
    }

    /// <summary>
    /// AN INTERFACE'S IDENTITY RECORD, which its descriptor's word 8
    /// (DescShape, a word only a class's descriptor uses) names: the family
    /// it was made from (CanonShape.FamilyOf), how many type arguments, and
    /// each argument's identity (ShapeDescriptor) -- a reference's descriptor
    /// as a shared copy's type context names it, a number's or an enum's
    /// box's. What Runtime.ShapedAs reads of each interface an object lists, to find
    /// IList of string when a shared method copy knows only at run time that
    /// its U is string. Only for a type whose every argument has one: not over
    /// a struct, a pointer, a Nullable, an array or anything made over a
    /// shared copy's own word -- but for a rectangular array's class, whose
    /// element is named by its exact identity where a shape names none
    /// (ElementIdentity), for Type.GetElementType. Read from the interface alone, so every
    /// unit's copy is the same bytes and the same relocations, as the
    /// descriptor is.
    /// </summary>
    private string? ShapeRecord(TypeSymbol t, string descriptor)
    {
        // ONCE A TYPE: a class's is named from every chain it is in (TypeContext).
        if (_shapeRecords.TryGetValue(descriptor, out string? had)) return had;
        string? made = MakeShapeRecord(t, descriptor);
        _shapeRecords[descriptor] = made;
        return made;
    }

    private readonly Dictionary<string, string?> _shapeRecords = new(StringComparer.Ordinal);

    private string? MakeShapeRecord(TypeSymbol t, string descriptor)
    {
        if (CanonShape.FamilyOf(t) is not long family || t.Decl is not { } decl
            || t.TemplateArgTypes.Count != decl.TemplateArgs.Count || t.TemplateArgTypes.Count > CanonShape.MostArguments)
        {
            return null;
        }
        int count = t.TemplateArgTypes.Count;
        List<string> identities = new(count);
        bool rectangular = RectangularRank(t) > 0;
        foreach (Type a in t.TemplateArgTypes)
        {
            // A rectangular array's element by its exact identity where a
            // shape names none (a struct, a Nullable, an array): typeof(T),
            // as an array's word 10 names it (ElementIdentity).
            string? identity = ShapeDescriptor(a) ?? (rectangular ? ElementIdentity(Unannotated(a)) : null);
            if (identity is null) return null;
            identities.Add(identity);
        }
        // 32-bit words (DescriptorLayout): the family (31 bits), the count,
        // then each argument's identity, an identity field.
        const int u = DescriptorLayout.WordBytes;
        byte[] words = new byte[(2 + count) * u];
        Put32(words, 0, family);
        Put32(words, u, count);
        DataItem record = new(descriptor + "$shape", words)
        {
            ReadOnly = true, Metadata = true, Align = u, FromLibrary = IsLibrary(t), Coalescible = decl.Specialised,
        };
        for (int i = 0; i < count; i++)
        {
            record.Relocs.Add(new DataReloc((2 + i) * u, identities[i], 0, DataField.Identity));
        }
        _m.Data.Add(record);
        return record.Name;
    }

    /// <summary>
    /// WHICH BOXED FACE AN INTERFACE IS (BoxedFaces), for its descriptor's
    /// flags, and the descriptor its word 10 names: for IComparable&lt;X&gt;
    /// and IEquatable&lt;X&gt;, X's own -- a string's, or the box of a number,
    /// a bool or a char -- the one type that implements it so; for
    /// IFormattable, bool's box, the one primitive that does not. Nothing for
    /// any other interface, nor for one over any other X (an enum, a class,
    /// a struct), which no box or string implements without naming it.
    /// Read from the interface alone, so every unit's copy of its descriptor
    /// is the same bytes and the same relocations, as a box's is.
    /// </summary>
    private int BoxedFaceFlags(TypeSymbol t, out string? faceOf)
    {
        faceOf = null;
        Type? argument = t.TemplateArgTypes.Count == 1 ? t.TemplateArgTypes[0] : null;
        switch (BoxedFaces.Of(t, argument))
        {
            case BoxedFaces.Face.Comparable:
                return TypeFlagFaceComparable;
            case BoxedFaces.Face.Formattable:
                faceOf = BoxDescriptor(Type.Bool);
                return TypeFlagFaceFormattable;
            case BoxedFaces.Face.Convertible:
                return TypeFlagFaceConvertible;
            case BoxedFaces.Face.ComparableOf or BoxedFaces.Face.EquatableOf when argument is not null:
                if (argument.Prim == Prim.String && !argument.IsArray && !argument.IsNullableValue && !argument.IsPointer)
                {
                    faceOf = StringDescriptor();
                    return TypeFlagFaceOf;
                }
                if (argument.Symbol is null && !argument.IsArray && !argument.IsNullableValue && !argument.IsPointer
                    && BoxedFaces.IsPrimitive(argument.Prim))
                {
                    faceOf = BoxDescriptor(argument);
                    return TypeFlagFaceOf;
                }
                return 0;
            default:
                return 0;
        }
    }

    /// WHAT A VARIANT INTERFACE'S ARGUMENTS ARE AND HOW THEY MAY VARY, for the
    /// run-time type test (Runtime.DescribedAs, VariantFits): a
    /// `(object)funcOfString is Func&lt;object&gt;` is true in .NET, and so is
    /// a List&lt;string&gt; tested for IEnumerable&lt;object&gt;, though neither
    /// object's descriptor names that type. Null for a type whose template
    /// declares no variance, and for one whose arguments are not all known
    /// here -- tested for its exact type only, as before.
    ///
    /// The record: the template's identity (`vf_`, one per template and
    /// arity, shared by every unit), the argument count, then for each
    /// argument its declared variance (1 out, 2 in), 4 added for a reference
    /// type, and its descriptor -- a class's, an interface's, an array's or
    /// a string's; 1 for object, which every reference converts to; a value
    /// type's box, compared for identity only.
    /// </summary>
    private string? VarianceRecord(TypeSymbol t)
    {
        // NOT A SHARED COPY'S: its arguments are the copy's word, which names
        // no type (object, as the copy binds it) -- recorded as object, every
        // List<Item> was an IReadOnlyList<U> by covariance in shared code,
        // whatever U was.
        if (t.Decl is not { Template: string template } made || made.TemplateArgs.Count == 0
            || t.TemplateArgTypes.Count != made.TemplateArgs.Count
            || CanonicalCopy(t) || t.Name.Contains(Monomorphiser.CanonName, StringComparison.Ordinal))
        {
            return null;
        }
        int n = made.TemplateArgs.Count;
        if (!(_b.Types.TryGetValue(template + "`" + n, out TypeSymbol? open) || _b.Types.TryGetValue(template, out open))
            || open.Decl is not { } declared || declared.TypeParams.Count != n
            || declared.TypeParams.All(p => p.Variance == Variance.None))
        {
            return null;
        }
        string sym = "vr_" + TypeKey(t);
        if (_varianceRecords.Contains(sym))
        {
            return sym;
        }
        // 32-bit words (DescriptorLayout): the family record (a same field),
        // the count, then per argument its kind and its descriptor (an
        // identity field; null for object, which every reference is).
        const int u = DescriptorLayout.WordBytes;
        byte[] block = new byte[(2 + 2 * n) * u];
        Put32(block, u, n);
        List<DataReloc> relocs = new();
        for (int i = 0; i < n; i++)
        {
            Type a = t.TemplateArgTypes[i];
            // A shared copy's stand-in argument (__canon) is no type to
            // compare: such a copy is tested for its exact type only.
            if (a.IsError || a.ParamName is not null || a.IsPointer || a.IsNullableValue || a.Symbol?.Name.Contains(Monomorphiser.CanonName, StringComparison.Ordinal) == true)
            {
                return null;
            }
            bool reference = (a.IsReference || a.Prim == Prim.Any || a.IsArray) && !a.IsNullableValue;
            long kind = (declared.TypeParams[i].Variance switch { Variance.Out => 1, Variance.In => 2, _ => 0 }) | (reference ? 4 : 0);
            Put32(block, (2 + 2 * i) * u, kind);
            // OBJECT, however it is spelt -- the keyword or the class: its
            // descriptor is the runtime's own, made in one unit only, and
            // asking for it here laid down a second t_object in this one.
            if (reference && !a.IsArray && (a.Prim == Prim.Any && a.Symbol is null
                || a.Symbol is TypeSymbol named && "t_" + TypeKey(named) == ObjectDispatch))
            {
                continue;
            }
            string? described = reference ? ElementDescriptor(a.AsNonNullable()) : BoxDescriptor(a);
            if (described is null)
            {
                return null;
            }
            relocs.Add(new DataReloc((3 + 2 * i) * u, described, 0, DataField.Identity));
        }
        string family = "vf_" + Safe(open.Key) + "_" + n;
        if (_varianceRecords.Add(family))
        {
            byte[] one = new byte[u];
            Put32(one, 0, n);
            _m.Data.Add(new DataItem(family, one) { ReadOnly = true, Metadata = true, Align = u, Coalescible = true });
        }
        _varianceRecords.Add(sym);
        DataItem record = new(sym, block) { ReadOnly = true, Metadata = true, Align = u, Coalescible = true };
        record.Relocs.Add(new DataReloc(0, family, 0, DataField.Same));
        record.Relocs.AddRange(relocs);
        _m.Data.Add(record);
        return sym;
    }

    private readonly HashSet<string> _varianceRecords = new(StringComparer.Ordinal);

    /// <summary>
    /// A type's slots (Module.TypeSlots): a class's every virtual of its
    /// chain and the slots every class shares; an interface's own methods'.
    /// </summary>
    private void RecordSlots(TypeSymbol t, string sym)
    {
        // ONLY WHAT IS DECLARED ALREADY: a type whose members wait to be
        // declared (TypeSymbol.MembersPending) -- in its own right or along
        // its chain -- is not declared here to be counted. Another image's
        // descriptor named here (ShadowDescriptor) declares nothing, and so
        // records nothing; this unit's own is recorded again once its build
        // has declared its members. Declaring every type a unit named a
        // descriptor of lowered the bodies they held, and the K8 image's GUI
        // module kept library code it may not keep. A type no unit recorded
        // the link takes by its holders.
        for (TypeSymbol? pending = t; pending is not null; pending = pending.Base)
            if (pending.MembersPending) return;
        SortedSet<long> slots = new();
        int w = _t.WordSize;
        if (t.Kind == TypeKind.Interface)
        {
            foreach (MethodSymbol m in t.Methods.Where(m => m.VtableSlot >= 0)) slots.Add(SlotFromAnchor(m.VtableSlot));
        }
        else
        {
            foreach (int shared in new[] { _b.ToStringSlot, _b.EqualsSlot, _b.HashSlot, _b.CompareSlot })
                if (shared >= 0) slots.Add(SlotFromAnchor(shared));
            for (TypeSymbol? s = t; s is not null; s = s.Base)
                foreach (MethodSymbol m in s.Methods.Where(m => m.VtableSlot >= 0 && !m.Static)) slots.Add(SlotFromAnchor(m.VtableSlot));
        }
        if (!_m.TypeSlots.TryGetValue(sym, out SortedSet<long>? had)) _m.TypeSlots[sym] = slots;
        else had.UnionWith(slots);
    }

    /// <summary>
    /// The descriptor and vtable of a class, built once and on demand.
    ///
    /// Interface slots come first and are numbered program-wide by the
    /// binder, so a caller holding only the interface reaches the method by
    /// slot number and nothing else. Class virtuals follow. ToString and
    /// Equals have slots every class shares, filled with shared stubs when
    /// the class declares neither.
    /// </summary>
    private string ClassDescriptor(TypeSymbol t)
    {
        // A STRUCT'S OR AN ENUM'S TYPE IS ITS BOX'S, which is what an object
        // holding one has: a class's descriptor made for one named members
        // only a class has, and a tuple shape's none ever written.
        if (t.Kind is TypeKind.Struct or TypeKind.Enum)
        {
            return BoxDescriptor(Type.Plain(t, t.Kind == TypeKind.Enum ? t.EnumUnderlying : Prim.Void));
        }
        if (_descriptors.TryGetValue(t, out string? sym))
        {
            return sym;
        }

        sym = "t_" + TypeKey(t);
        _descriptors[t] = sym;
        RecordSlots(t, sym);

        if (t.Decl?.Elsewhere == true)
        {
            ShadowDescriptor(t, sym);
            return sym;
        }

        int slots = t.Kind == TypeKind.Class ? Math.Max(Math.Max(_b.ToStringSlot, _b.CompareSlot), Math.Max(_b.EqualsSlot, _b.HashSlot)) + 1 : 0;
        // ValueType's and Enum's fill no slot (below): object's four words.
        for (TypeSymbol? s = t.IsBoxBase ? null : t; s is not null; s = s.Base)
        {
            foreach (int interfaceSlot in s.InterfaceImplementations.Keys) slots = Math.Max(slots, interfaceSlot + 1);
            foreach (MethodSymbol m in s.Methods.Where(m => m.VtableSlot >= 0))
            {
                slots = Math.Max(slots, m.VtableSlot + 1);
            }
        }
        // Its members declared now, by this descriptor's own build: its slots
        // recorded, where they were pending when it was named (RecordSlots).
        RecordSlots(t, sym);

        MethodSymbol?[] table = new MethodSymbol?[slots];
        List<TypeSymbol> chain = new();
        for (TypeSymbol? s = t; s is not null; s = s.Base)
        {
            chain.Insert(0, s);
        }
        // ValueType AND Enum ARE NEVER AN OBJECT'S OWN TYPE: a box is its own
        // type, deriving from them (BoxBases), and a call through either goes
        // through the box's table. Their slots stay empty, so a program that
        // boxes an enum does not link Enum's members for nothing.
        foreach (TypeSymbol s in t.IsBoxBase ? new List<TypeSymbol>() : chain)
        {
            foreach (var implementation in s.InterfaceImplementations)
                table[implementation.Key] = implementation.Value.Abstract ? null : implementation.Value;
            foreach (MethodSymbol m in s.Methods.Where(m => m.VtableSlot >= 0))
            {
                table[m.VtableSlot] = m.Abstract ? null : m;
            }
        }

        byte[] block = DescriptorBlock(slots);
        HeadInt(block, DescSize, Math.Max(t.InstanceSize, t.Kind == TypeKind.Class ? _t.ObjectHeaderBytes : 1));
        HeadInt(block, DescDepth, t.Depth);
        HeadInt(block, DescPayload, _t.ObjectHeaderBytes);
        if (t.Kind == TypeKind.Class && OwnsStorage(t)) HeadInt(block, DescGcFlags, GcOwnsStorage);
        int classFlags = ClassFlags(t);
        if (classFlags != 0) HeadInt(block, DescFlags, classFlags);

        // THE SHARED COPIES ITS CHAIN STANDS ON (DataItem.SharedCopies): a
        // field of one is keyed by the copy (FieldKey), and the owned-field
        // maps of this class name it through them.
        List<string>? shared = null;
        foreach (TypeSymbol s in chain)
        {
            if (s.Decl is not { Canon: not null }) continue;
            string copy = "t_" + FieldOwnerKey(s);
            if (!(shared ??= new()).Contains(copy)) shared.Add(copy);
        }
        DataItem item = new(sym, block) { ReadOnly = true, Metadata = true, Descriptor = true, Align = 8, FromLibrary = IsLibrary(t), SystemCode = SystemCode(t), SourcePath = SourcePathOf(t), Coalescible = t.Structural || t.Decl?.Specialised == true, GenericCode = t.Decl is { InGenericCode: true },
            Exported = t.Decl?.LocalOnly != true, SharedCopies = shared?.ToArray() };
        _m.Data.Add(item);
        HeadRef(item, DescName, InternNameBytes(DescriptorName(FullTypeName(t))));

        // The reference map covers the whole instance, base fields included:
        // the collector holds an object, not a class chain, and must not walk
        // one to find the pointers in it.
        {
            List<(int, Corsac.Lang.Type)> fields = new();
            List<(int, TypeSymbol)> values = new();
            foreach (TypeSymbol s in chain)
            {
                fields.AddRange(TracedFields(s, 0));
                values.AddRange(ValueBlocks(s, 0));
            }
            string? map = ReferenceMap(TypeKey(t), fields, Math.Max(t.InstanceSize, t.Kind == TypeKind.Class ? _t.ObjectHeaderBytes : 1), t.Decl, values);
            if (map is not null)
            {
                HeadRef(item, DescRefMap, map);
            }
            if (map is not null && values.Count > 0)
            {
                HeadInt(block, DescGcFlags, (t.Kind == TypeKind.Class && OwnsStorage(t) ? GcOwnsStorage : 0) | GcValueBlocks);
            }
        }

        // The display: every ancestor's descriptor, root first, self last,
        // the first eight inline (WriteDisplay).
        WriteDisplay(item, chain.Select(ClassDescriptor).ToList(), TypeKey(t));

        // The interfaces: every one the class or an ancestor implements,
        // sorted by symbol name so lookups are deterministic, a counted list
        // (WriteInterfaces).
        {
            List<TypeSymbol> faces = new();
            foreach (TypeSymbol s in chain)
            {
                foreach (TypeSymbol i in s.Interfaces)
                {
                    AddInterfaceClosure(i, faces);
                }
            }
            // The doc promises this array sorted (ascending by descriptor
            // address at link time, which lowering cannot know); a symbol
            // is the closest stand-in available here, and it is what makes
            // the layout deterministic across a rebuild.
            // Named first, in closure order, and then sorted by the names: a
            // descriptor is MADE the first time it is named, so naming them
            // inside the comparison made them in whatever order the sort
            // happened to compare in.
            foreach (TypeSymbol face in faces) InterfaceDescriptor(face);
            faces.Sort((a, b) => string.CompareOrdinal(InterfaceDescriptor(a), InterfaceDescriptor(b)));
            WriteInterfaces(item, "f_" + TypeKey(t), faces.Select(InterfaceDescriptor).ToList());
        }

        if (t.Kind == TypeKind.Class && TypeContext(t, chain) is string context)
        {
            HeadRef(item, DescTypeContext, context);
        }

        for (int i = 0; i < slots; i++)
        {
            int at = SlotOffset(i);
            // ValueType's and Enum's fill nothing, object's stubs neither:
            // Enum's compare slot found Enum.CompareTo (OwnCompare), and with
            // it every integer's box its Number unboxes, in any program that
            // boxed an enum.
            string? target = t.IsBoxBase ? null : SlotTarget(t, i, table[i]);

            if (target is not null)
            {
                item.Relocs.Add(SlotReloc(at, target));
            }
        }

        return sym;
    }

    /// <summary>
    /// Another unit's class, as its descriptor will be: the words lowering
    /// writes for any class, and the virtual slots its own and its ancestors'
    /// overrides fill (Module.ShadowData). Only a class no generic copy is
    /// made of, whose every method its own unit emits; a slot object's shared
    /// stubs would fill is left empty, so nothing names a stub this unit has
    /// not made.
    /// </summary>
    private void ShadowDescriptor(TypeSymbol t, string sym)
    {
        if (t.Kind != TypeKind.Class || _m.ShadowData.ContainsKey(sym)) return;
        for (TypeSymbol? s = t; s is not null; s = s.Base)
            if (s.Decl is null || s.Decl.Template is not null || s.Decl.Specialised || s.Decl.TypeParams.Count > 0) return;
        int slots = Math.Max(Math.Max(_b.ToStringSlot, _b.CompareSlot), Math.Max(_b.EqualsSlot, _b.HashSlot)) + 1;
        List<TypeSymbol> chain = new();
        for (TypeSymbol? s = t; s is not null; s = s.Base) chain.Insert(0, s);
        foreach (TypeSymbol s in chain)
        {
            foreach (int interfaceSlot in s.InterfaceImplementations.Keys) slots = Math.Max(slots, interfaceSlot + 1);
            foreach (MethodSymbol m in s.Methods.Where(m => m.VtableSlot >= 0)) slots = Math.Max(slots, m.VtableSlot + 1);
        }
        MethodSymbol?[] table = new MethodSymbol?[slots];
        foreach (TypeSymbol s in t.IsBoxBase ? new List<TypeSymbol>() : chain)
        {
            foreach (var implementation in s.InterfaceImplementations)
                table[implementation.Key] = implementation.Value.Abstract ? null : implementation.Value;
            foreach (MethodSymbol m in s.Methods.Where(m => m.VtableSlot >= 0))
                table[m.VtableSlot] = m.Abstract ? null : m;
        }
        byte[] block = DescriptorBlock(slots);
        HeadInt(block, DescSize, Math.Max(t.InstanceSize, _t.ObjectHeaderBytes));
        HeadInt(block, DescDepth, t.Depth);
        HeadInt(block, DescPayload, _t.ObjectHeaderBytes);
        if (OwnsStorage(t)) HeadInt(block, DescGcFlags, GcOwnsStorage);
        // Its flags word as its own unit's descriptor has it (ClassFlags):
        // what Devirtualize folds a test of it to, and what the lifetime
        // rules read of its fields (Escape.FieldsOwnNothing).
        int classFlags = ClassFlags(t);
        if (classFlags != 0) HeadInt(block, DescFlags, classFlags);
        DataItem item = new(sym, block) { ReadOnly = true, Metadata = true, Descriptor = true, Align = 8, Exported = false };
        for (int i = 0; i < slots; i++)
            if (table[i] is { } m && m.Decl is not null && m.Owner?.Decl?.Elsewhere == true && m.Owner.Decl.Template is null)
                item.Relocs.Add(SlotReloc(SlotOffset(i), CallLabel(m)));
        _m.ShadowData[sym] = item;
    }

    /// <summary>
    /// A class descriptor's flags word (DescFlags), the one answer its own
    /// descriptor and every unit's shadow of it give: a rectangular array's
    /// class and its rank (RectangularFlags), equatable by a typed Equals, a
    /// delegate's object, a multicast one, abstract or static, and fields
    /// that own nothing.
    /// </summary>
    private int ClassFlags(TypeSymbol t)
        => t.Kind != TypeKind.Class ? 0
            : RectangularFlags(RectangularRank(t))
            | (EquatableSlot is not null && TypedEquals(t) is not null ? TypeFlagEquatable : 0)
            | (DelegateObject(t) ? TypeFlagDelegateObject : 0)
            | (MulticastObject(t) ? TypeFlagMulticastObject : 0)
            | (t.Decl is { } declared && (declared.Mods.HasFlag(Mods.Abstract) || declared.Mods.HasFlag(Mods.Static)) ? TypeFlagAbstract : 0)
            | (CopiedChain(t) ? TypeFlagFieldsOwnNothing : 0);

    /// <summary>
    /// A RECTANGULAR ARRAY'S CLASS (the class library's __Rectangular2 and
    /// __Rectangular3 of an element, Parser's T[,] and T[,,]), and rank three
    /// beside it: flag bits no descriptor of any kind has. Not a box's kind
    /// bits (12-19), which an unbox's kinship test reads from any object's
    /// descriptor, nor an interface's ArrayFace (2048), which DescribedAs
    /// reads from a wanted class too. What Type.IsArray and GetArrayRank read
    /// (IntrinsicMember, Runtime.TypeArrayRank); its element is its type
    /// context's identity record's argument (TypeContext,
    /// Runtime.TypeArrayElement).
    /// </summary>
    private const int TypeFlagRectangular = 0x40000000, TypeFlagRankThree = unchecked((int)0x80000000);

    private static int RectangularFlags(int rank) => rank == 2 ? TypeFlagRectangular : rank == 3 ? TypeFlagRectangular | TypeFlagRankThree : 0;

    /// <summary>The rank of a rectangular array's class, 0 for any other type.</summary>
    private static int RectangularRank(TypeSymbol t)
    {
        if (t.Kind != TypeKind.Class || t.Decl is not { Specialised: true, Template: string template } || t.TemplateArgTypes.Count != 1) return 0;
        string name = template[(template.LastIndexOf('.') + 1)..];
        return name == CompilerAbi.Rectangular + "2" ? 2 : name == CompilerAbi.Rectangular + "3" ? 3 : 0;
    }

    /// <summary>DescGcFlags on a class: it gives its storage back when freed (Runtime.FreeStorageOf, IOwnsStorage).</summary>
    private const long GcOwnsStorage = 2;

    /// <summary>DescGcFlags on a class or a box: it holds a struct by pointer, listed after its reference map (ValueBlockList).</summary>
    private const long GcValueBlocks = 4;

    /// <summary>Whether the class or an ancestor implements IOwnsStorage.</summary>
    private static bool OwnsStorage(TypeSymbol t)
    {
        for (TypeSymbol? s = t; s is not null; s = s.Base)
        {
            List<TypeSymbol> faces = new();
            foreach (TypeSymbol face in s.Interfaces) AddInterfaceClosure(face, faces);
            if (faces.Any(face => face.Name == "IOwnsStorage")) return true;
        }
        return false;
    }

    private static void AddInterfaceClosure(TypeSymbol face, List<TypeSymbol> into)
    {
        if (into.Contains(face))
        {
            return;
        }
        into.Add(face);
        foreach (TypeSymbol parent in face.Interfaces)
        {
            AddInterfaceClosure(parent, into);
        }
    }

    private bool _hasObjectEquals, _hasObjectToString;

    /// <summary>object.Equals: the same object or not. Shared by every class that declares none.</summary>
    private string ObjectEqualsStub()
    {
        const string name = ObjectEqualsName;
        if (!_hasObjectEquals)
        {
            _hasObjectEquals = true;
            Function f = new(name, IrType.I32) { Coalescible = true };
            VReg a = f.NewReg(IrTypes.Word, "this");
            VReg b = f.NewReg(IrTypes.Word, "other");
            f.Params.Add(a);
            f.Params.Add(b);
            Builder e = new(f, f.NewBlock("entry"));
            e.Ret(RegOperand.Of(e.Binary(Opcode.Eq, a, b)));
            _m.Functions.Add(f);
        }
        return name;
    }

    /// <summary>object.ToString: the type's name, read out of the object's own descriptor.</summary>
    private string ObjectToStringStub()
    {
        const string name = ObjectToStringName;
        if (!_hasObjectToString)
        {
            _hasObjectToString = true;
            Function f = new(name, IrTypes.Word) { Coalescible = true };
            VReg self = f.NewReg(IrTypes.Word, "this");
            f.Params.Add(self);
            Builder e = new(f, f.NewBlock("entry"));
            VReg vt = e.Load(IrTypes.Word, self, 0);
            VReg nm = FullNameOf(e, ReadRef(e, vt, AtAnchor(DescName), DataField.Same, nullable: false));
            // AS Type.ToString WRITES IT, which is what object.ToString is in
            // .NET: List`1[System.Int32], a generic's arguments named without
            // the assemblies its FullName qualifies them with.
            if (HasStringMethod(Prelude.TypeTextMethod)
                && StringMethod(new MethodDecl { Name = name, Line = 0, Col = 0 }, Prelude.TypeTextMethod, 1, "an object's text") is MethodSymbol text)
            {
                nm = e.Call(CallLabel(text), IrTypes.Word, R(nm))!;
            }
            e.Ret(RegOperand.Of(nm));
            _m.Functions.Add(f);
        }
        return name;
    }

    /// <summary>A node to hang a diagnostic on, for code nobody wrote.</summary>
    private static MethodDecl At(MethodSymbol m)
        => m.Decl ?? new MethodDecl { Name = m.Name, Line = 0, Col = 0 };

    /// <summary>
    /// A member of ValueTuple, written from the shape's items: `this` is the
    /// tuple's bytes, a tuple argument is too, an object argument is a box.
    /// </summary>
    private void EmitTupleMethod(MethodSymbol m)
    {
        TypeSymbol shape = m.Owner;
        Function f = new(Label(m), IrTypes.Of(m.Returns)) { Coalescible = true };
        VReg self = f.NewReg(IrTypes.Word, "this");
        f.Params.Add(self);
        foreach (ParamSymbol p in m.Params) f.Params.Add(f.NewReg(p.ByRef ? IrTypes.Word : IrTypes.Of(p.Type), p.Name));
        Function savedFn = _f; Builder savedB = _e; Dictionary<int, Block>? savedFail = _boundsFail; HelperContext context = EnterHelper();
        _f = f; _e = new Builder(f, f.NewBlock("entry")); _boundsFail = null;
        Builder e = _e;
        Node at = new MethodDecl { Name = f.Name, Line = 0, Col = 0 };
        Type shapeType = Type.Plain(shape, Prim.Void);
        string member = m.ExplicitMember ?? m.Name;
        bool typed = m.Params.Count == 1 && m.Params[0].Type.Symbol == shape;
        int n = shape.Fields.Count(fd => !fd.Static);

        // The other side as a tuple's bytes, when it is a box of this shape;
        // `otherwise` taken for null and anything else.
        VReg Unboxed(VReg obj, Block otherwise)
        {
            Block some = f.NewBlock("tmsome"), same = f.NewBlock("tmsame");
            e.Branch(obj, some, otherwise);
            e.SetBlock(some);
            VReg want = e.Address(BoxDescriptor(shapeType), _t.DescriptorBytes);
            e.Branch(e.Binary(Opcode.Eq, R(e.Load(IrTypes.Word, obj, 0)), R(want), IrType.I32), same, otherwise);
            e.SetBlock(same);
            return e.Binary(Opcode.Add, obj, _t.ObjectHeaderBytes);
        }

        switch (member)
        {
            case "ToString":
                e.Ret(R(e.Call(TupleToString(shape), IrTypes.Word, R(self))!));
                break;
            case "GetHashCode":
                e.Ret(R(e.Call(StructHash(shape), IrType.I32, R(self))!));
                break;
            case "Equals" when typed:
                e.Ret(R(e.Call(StructEquals(shape), IrType.I32, R(self), R(f.Params[1]))!));
                break;
            case "Equals":
            {
                Block no = f.NewBlock("teno");
                VReg other = Unboxed(f.Params[1], no);
                e.Ret(R(e.Call(StructEquals(shape), IrType.I32, R(self), R(other))!));
                e.SetBlock(no);
                e.Ret(Imm(0, IrType.I32));
                break;
            }
            case "CompareTo" when typed:
                e.Ret(R(e.Call(TupleCompare(shape), IrType.I32, R(self), R(f.Params[1]))!));
                break;
            case "CompareTo":
            {
                // ValueTuple's IComparable: null comes first, a box of any
                // other type is refused.
                Block none = f.NewBlock("tcnull"), wrong = f.NewBlock("tcwrong"), some = f.NewBlock("tcsome");
                e.Branch(f.Params[1], some, none);
                e.SetBlock(none);
                e.Ret(Imm(1, IrType.I32));
                e.SetBlock(some);
                VReg other = Unboxed(f.Params[1], wrong);
                e.Ret(R(e.Call(TupleCompare(shape), IrType.I32, R(self), R(other))!));
                e.SetBlock(wrong);
                if (RuntimeMethod("ArgumentFailure", 1) is MethodSymbol fail)
                {
                    Require(fail);
                    e.Call(CallLabel(fail), IrType.Void, R(e.Address(InternString(ShortTypeName(Type.Plain(shape, Prim.Void))))));
                }
                e.Emit(Opcode.Trap, null);
                e.Unreachable();
                break;
            }
            case var length when length.EndsWith("get_Length", StringComparison.Ordinal):
                e.Ret(Imm(n, IrType.I32));
                break;
            case var item when item.EndsWith("get_Item", StringComparison.Ordinal):
            {
                // ITuple's indexer: each item as an object, and outside them
                // IndexOutOfRangeException, as .NET's.
                VReg index = f.Params[1];
                int i = 0;
                foreach (FieldSymbol field in shape.Fields.Where(fd => !fd.Static))
                {
                    Block here = f.NewBlock("tihere"), next = f.NewBlock("tinext");
                    e.Branch(e.Binary(Opcode.Eq, R(index), Imm(i, IrType.I32), IrType.I32), here, next);
                    e.SetBlock(here);
                    VReg value = LoadPlace(PlaceOfField(field, self, at));
                    e.Ret(R(CouldBeObject(field.Type) ? value : BoxValue(at, value, field.Type)));
                    e.SetBlock(next);
                    i++;
                }
                if (RuntimeMethod("IndexOutOfRange", 0) is MethodSymbol outside)
                {
                    Require(outside);
                    e.Call(CallLabel(outside), IrType.Void);
                }
                e.Emit(Opcode.Trap, null);
                e.Unreachable();
                break;
            }
            default:
                throw new InvalidOperationException("no ValueTuple member " + member + " to write for " + shape.Name);
        }

        _m.Functions.Add(f);
        _f = savedFn; _e = savedB; _boundsFail = savedFail; LeaveHelper(context);
    }
}
