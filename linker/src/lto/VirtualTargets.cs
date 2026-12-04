using Corsac.Lang.Elf;
using Corsac.Lang.Ir;

namespace Corsac.Lang.Lto;

/// <summary>
/// WHAT A VIRTUAL CALL CAN REACH, over every descriptor in the image. A unit
/// compiled on its own names each of its virtual calls by one symbol no unit
/// defines -- `__virtual:` its declaring type, `+`, its slot (Escape.
/// VirtualCallee) -- and states its lifetime conditions on that symbol. Here
/// the symbol becomes the methods every descriptor that is the declaring type
/// or derives from it holds at the slot, read from the objects themselves:
/// a descriptor is a data symbol, its method slots, display and interface
/// list are relocations inside it, and the offsets its method table starts
/// at are the addends code stamps objects with. Nothing is decoded; what the
/// link holds is the symbol tables and relocations it holds anyway.
///
/// The answer is conservative where it can be nothing else: a slot one
/// descriptor fills with something that is not a function is not resolved,
/// and a call to it stays an escape. A type no descriptor is or derives from
/// has no objects, and its calls reach nothing; so does a slot no made type
/// fills, since a concrete type fills every slot of what it is (only an
/// abstract one, never made, leaves one empty).
/// </summary>
public static class VirtualTargets
{
    public const string Prefix = "__virtual:";

    /// <summary>
    /// A virtual symbol's parts: the declaring type, the class every receiver
    /// is known to be or derive from where the unit could say so (`@` and its
    /// descriptor: a call on a parameter declared as that class, Escape.
    /// VirtualCallee), and the slot. Null for a name that is not one.
    /// </summary>
    public static (string Declaring, string? Within, long Slot)? Parse(string name)
    {
        if (!name.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        int plus = name.LastIndexOf('+');
        if (plus <= Prefix.Length || !long.TryParse(name.AsSpan(plus + 1), out long slot)) return null;
        string type = name[Prefix.Length..plus];
        int at = type.IndexOf('@');
        return at < 0 ? (type, null, slot) : (type[..at], type[(at + 1)..], slot);
    }

    /// <summary>
    /// The name without its `@` class: every override of the slot, which is
    /// every target the `@` name has and more. A call's `@` is its function's
    /// class parameter, so the same call inlined into another function at the
    /// link is named otherwise there; its plain name is the one they share.
    /// </summary>
    public static string Plain(string name)
    {
        int at = name.IndexOf('@'), plus = name.LastIndexOf('+');
        return at < 0 || plus < at ? name : name[..at] + name[plus..];
    }

    // THE DESCRIPTOR'S LAYOUT (DescriptorLayout), past its start: the inline
    // display before the header (its entries the class's chain, itself last),
    // the deep display's and the interface list's references, the flags, gc
    // flags and reference map words; Head, where its method table begins
    // (Target.DescriptorBytes), the same on both targets.
    private static readonly int DeepDisplayAt = DescriptorLayout.HeaderWordOffset(DescriptorLayout.DeepDisplay);
    private static readonly int InterfacesAt = DescriptorLayout.HeaderWordOffset(DescriptorLayout.Interfaces);
    private static readonly int FlagsAt = DescriptorLayout.HeaderWordOffset(DescriptorLayout.Flags);
    private static readonly int GcFlagsAt = DescriptorLayout.HeaderWordOffset(DescriptorLayout.GcFlags);
    private static readonly int RefMapAt = DescriptorLayout.HeaderWordOffset(DescriptorLayout.RefMap);
    private static readonly int MarkAt = DescriptorLayout.HeaderWordOffset(DescriptorLayout.Mark);
    private const int Head = DescriptorLayout.HeadBytes;
    private const int InlineDisplayBytes = DescriptorLayout.InlineDisplay * DescriptorLayout.WordBytes;

    private static bool IsDescriptor(string name) => name.Length > 2 && name[1] == '_' && name[0] is 't' or 'q' or 'v' or 'b';

    /// <summary>
    /// The generic a SHARED FACE is of -- `i_Func$0024__canon`, the type the
    /// one body every reference instantiation of a generic runs calls through
    /// -- its name up to its first type argument; null for any other type.
    /// </summary>
    public static string? SharedFace(string type)
    {
        if (!type.Contains("$0024__canon", StringComparison.Ordinal)) return null;
        int at = type.IndexOf("$0024", StringComparison.Ordinal);
        return type[..(at + "$0024".Length)];
    }

    /// <summary>
    /// Whether a type whose ancestry is `ancestors` is a `declaring` to a call:
    /// one of them, or, for a shared face, any instantiation of its generic --
    /// a Func<string> lambda is the Func<__canon> Lazy<T>'s shared body calls.
    /// </summary>
    public static bool Answers(IReadOnlySet<string> ancestors, string declaring)
        => ancestors.Contains(declaring) || SharedFace(declaring) is string generic && ancestors.Any(up => up.StartsWith(generic, StringComparison.Ordinal))
        || OfSharedFace(ancestors, declaring);

    /// <summary>
    /// AN OBJECT SHARED CODE MADE, the other way round: stamped for every
    /// analysis with the type the shared code names -- `t_Holder$0024__canon`
    /// (Builder.StoreDescribed) -- and written with the instantiation its
    /// type context or its caller's dictionary found, any of that generic's.
    /// It is a HolderBase&lt;string&gt; to a call when one of its ancestors is
    /// a shared face of HolderBase's: every instantiation runs that face's
    /// code at each slot.
    /// </summary>
    public static bool OfSharedFace(IEnumerable<string> ancestors, string declaring)
        => ancestors.Any(up => SharedFace(up) is string family && declaring.StartsWith(family, StringComparison.Ordinal));

    /// <summary>Whether any object may answer `declaring` outside its tables (MayAnswer's interfaces, whatever the descriptor).</summary>
    public static bool AnsweredOutsideTables(string declaring)
    {
        foreach ((_, Func<string, bool> face) in Kinds)
            if (face(declaring)) return true;
        return false;
    }

    /// <summary>
    /// WHETHER AN OBJECT STAMPED WITH A DESCRIPTOR MAY ANSWER AN INTERFACE ITS
    /// TABLES DO NOT NAME. Three kinds of object do:
    /// - a box (b_) or the string (q_string), its system interfaces --
    ///   IComparable, IComparable&lt;T&gt;, IEquatable&lt;T&gt;, IFormattable,
    ///   IConvertible (BoxedFaces, IsBoxedFace) -- in those interfaces' slots,
    ///   listing none of them so that every unit's copy of a box is one table
    ///   though only some units make IEquatable&lt;int&gt;;
    /// - an array (q_array_), its sequence faces (IsArrayFace);
    /// - an array's walker, IEnumerator&lt;T&gt;.
    /// A call declared on one of those interfaces counts every such object
    /// among those it can run on, and what each holds at the slot among its
    /// targets; more than the object answers is only ever more targets.
    /// ONLY THOSE (AnsweredOutsideTables): any interface at all made every
    /// one of a program's interface calls one a box might answer, and a box
    /// fills no slot of the runtime's own IOwnsElements -- "no descriptor
    /// fills the slot", the call left unresolved, and with it every method of
    /// every live type reached, every getter's address taken: a program of
    /// arrays and statics needed a collector again (762, 764, 767, 768).
    /// </summary>
    public static bool MayAnswer(string descriptor, string declaring)
    {
        // A loop, no closure: asked of every descriptor for every call.
        foreach ((Func<string, bool> isObject, Func<string, bool> face) in Kinds)
            if (isObject(descriptor) && face(declaring)) return true;
        return false;
    }

    /// <summary>
    /// THE KINDS OF OBJECT THAT ANSWER INTERFACES OUTSIDE THEIR TABLES, each
    /// with the interfaces it answers so: what MayAnswer and
    /// AnsweredOutsideTables both read, so a kind added here is both.
    /// </summary>
    private static readonly (Func<string, bool> Object, Func<string, bool> Face)[] Kinds =
    {
        (d => d.StartsWith("b_", StringComparison.Ordinal) || d == "q_string", IsBoxedFace),
        (d => d.StartsWith("q_array_", StringComparison.Ordinal), IsArrayFace),
        (d => d.StartsWith("t_ArrayEnumerator$0024", StringComparison.Ordinal), declaring => IsInterfaceOf(declaring, "IEnumerator", generic: true)),
    };

    /// <summary>
    /// AND AN ARRAY ITS SEQUENCE INTERFACES, which its table names none of
    /// either (Lowering.ArrayFaces' families): IEnumerable, ICollection and
    /// IList, which System.Array is, and IEnumerable, ICollection, IList,
    /// IReadOnlyCollection and IReadOnlyList of any element -- an element the
    /// array is not of is only more targets. (Its walker's IEnumerator&lt;T&gt;
    /// is MayAnswer's own case.) Leaving out the non-generic ICollection and IList left Array's
    /// own Count and indexer calls with no array among their targets.
    /// </summary>
    public static bool IsArrayFace(string declaring)
        => IsInterfaceOf(declaring, "IEnumerable", generic: false)
        || IsInterfaceOf(declaring, "ICollection", generic: false) || IsInterfaceOf(declaring, "IList", generic: false)
        || IsInterfaceOf(declaring, "IEnumerable", generic: true) || IsInterfaceOf(declaring, "ICollection", generic: true)
        || IsInterfaceOf(declaring, "IList", generic: true) || IsInterfaceOf(declaring, "IReadOnlyCollection", generic: true)
        || IsInterfaceOf(declaring, "IReadOnlyList", generic: true);

    /// <summary>Whether an interface's descriptor is the global namespace's `plain`, over arguments or none, as Lowering keys it.</summary>
    private static bool IsInterfaceOf(string declaring, string plain, bool generic)
        => declaring.StartsWith("i_", StringComparison.Ordinal) && declaring.AsSpan(2).StartsWith(plain, StringComparison.Ordinal)
        && (generic ? declaring.AsSpan(2 + plain.Length).StartsWith("$0024", StringComparison.Ordinal) : declaring.Length == 2 + plain.Length);

    /// <summary>
    /// Whether an interface's descriptor is one of the system interfaces a box
    /// or a string answers (BoxedFaces.Of): IComparable, IFormattable or
    /// IConvertible (Lowering.ConvertibleSlots: every primitive's box, an
    /// enum's and the string's), or
    /// IComparable&lt;X&gt; or IEquatable&lt;X&gt; of any X -- by its name, in
    /// the global namespace or System's, as Lowering keys it ("i_IComparable",
    /// "i_IEquatable$0024int", "i_System$002eIFormattable"). An X no box
    /// answers for is only more targets.
    /// </summary>
    public static bool IsBoxedFace(string declaring)
    {
        if (!declaring.StartsWith("i_", StringComparison.Ordinal)) return false;
        string name = declaring[2..];
        const string system = "System$002e";
        if (name.StartsWith(system, StringComparison.Ordinal)) name = name[system.Length..];
        int cut = name.IndexOf('$');
        string bare = cut < 0 ? name : name[..cut];
        return cut < 0 ? bare is "IComparable" or "IFormattable" or "IConvertible" : bare is "IComparable" or "IEquatable";
    }

    /// <summary>
    /// Each of <paramref name="wanted"/> (virtual symbols) that can be
    /// resolved, to the functions it reaches.
    /// With <paramref name="made"/>, only what the descriptors it names hold
    /// (Made, MadeIn): a closed image's types nothing makes run nothing.
    /// </summary>
    /// <remarks>
    /// `elsewhere` names functions another image defines (a kernel's, to its
    /// module): a slot holding one holds a function, which the answer lists
    /// as it lists the image's own, rather than a word it cannot say.
    /// </remarks>
    public static Dictionary<string, string[]> Resolve(List<(string Name, ObjectFile Object)> inputs, IEnumerable<string> wanted, Made? made = null,
        Func<string, bool>? elsewhere = null)
    {
        Dictionary<string, string[]> answers = new(StringComparer.Ordinal);
        string[] names = wanted.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        // (No index made where no name is a slot's.)
        if (names.Length == 0 || !names.Any(name => Parse(name) is not null)) return answers;
        Index index = IndexOf(inputs);
        // EACH NAME ON WHICHEVER THREAD IS FREE. A name's answer is the
        // index's alone -- read-only once made whole (Whole) -- so the names
        // are answered side by side, each thread taking the next and
        // counting into a tally of its own (Made.Again), and the answers are
        // then put in the names' order and the tallies added: sums and a
        // set's union, the same whoever counted what. A trace is said in
        // order, on one thread.
        string[]?[] reached = new string[]?[names.Length];
        int threads = Switches.TraceVirtuals ? 1 : Math.Max(1, Math.Min(Environment.ProcessorCount, names.Length / 64));
        index.Whole();
        Made?[] tallies = new Made?[threads];
        Exception?[] failed = new Exception?[threads];
        int next = -1;
        void Answer(int thread)
        {
            Made? tally = tallies[thread] = made?.Again();
            try
            {
                for (int k; (k = Interlocked.Increment(ref next)) < names.Length;)
                {
                    if (Parse(names[k]) is not var (declaring, within, slot)) continue;
                    reached[k] = index.Targets(declaring, slot, tally, within, elsewhere);
                    if (Switches.TraceVirtuals)
                        Console.Error.WriteLine("virtual " + names[k] + " slot " + slot + " -> " + (reached[k] is null ? "unresolved" : "[" + string.Join(",", reached[k]!) + "]"));
                }
            }
            catch (Exception error) { failed[thread] = error; }
        }
        Task[] others = new Task[threads - 1];
        for (int t = 0; t < others.Length; t++) { int thread = t + 1; others[t] = Task.Run(() => Answer(thread)); }
        Answer(0);
        Task.WaitAll(others);
        foreach (Exception? error in failed)
            if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        for (int k = 0; k < names.Length; k++)
            if (reached[k] is string[] targets) answers[names[k]] = targets;
        if (made is not null)
            foreach (Made? tally in tallies)
                if (tally is not null) made.Add(tally);
        return answers;
    }

    /// <summary>
    /// The function the descriptor <paramref name="descriptor"/> holds
    /// <paramref name="offset"/> bytes in -- what a virtual call made on an
    /// object stamped with it runs -- or null: no function there, or more
    /// than one descriptor by that name (two units' local types).
    /// </summary>
    public static string? MethodAt(List<(string Name, ObjectFile Object)> inputs, string descriptor, long offset)
        => IndexOf(inputs).MethodAt(descriptor, offset);

    /// <summary>
    /// Whether an object stamped with <paramref name="descriptor"/> is a
    /// <paramref name="type"/> (the type itself or one it derives from or
    /// implements); null when the descriptor is not one known here.
    /// </summary>
    public static bool? IsA(List<(string Name, ObjectFile Object)> inputs, string descriptor, string type)
        => IndexOf(inputs).IsA(descriptor, type);

    /// <summary>Whether a word of an object stamped with a descriptor is never read as a reference (Index.HoldsNoReference).</summary>
    public static bool HoldsNoReference(List<(string Name, ObjectFile Object)> inputs, string descriptor, long at, long? offset)
        => IndexOf(inputs).HoldsNoReference(descriptor, at, offset);

    /// <summary>
    /// EVERY METHOD AN OBJECT OF ONE OF `types` OR DERIVED FROM ONE MAY RUN
    /// THROUGH A SLOT: what any descriptor holds at a method slot where that
    /// descriptor is, or derives from, one of them. Where another image (a
    /// kernel's module) may hold such an object and call through its
    /// slots, or derive from the type and override them, these are the
    /// methods it may reach -- every other method a slot holds is called
    /// through slots only by this image.
    /// </summary>
    public static HashSet<string> MethodsHeldBy(List<(string Name, ObjectFile Object)> inputs, IReadOnlySet<string> types)
        => IndexOf(inputs).MethodsHeldBy(types);

    /// <summary>Every type some descriptor here is, or derives from, that no input defines: another image's.</summary>
    public static HashSet<string> ForeignAncestors(List<(string Name, ObjectFile Object)> inputs) => IndexOf(inputs).ForeignAncestors();

    /// <summary>Whether a name is a descriptor's (a class's, an interface's, a box's).</summary>
    public static bool IsDescriptorName(string name) => IsDescriptor(name);

    /// <summary>Every type each of <paramref name="types"/> is, itself and all its ancestors, together.</summary>
    public static HashSet<string> Ancestry(List<(string Name, ObjectFile Object)> inputs, IEnumerable<string> types)
    {
        Index index = IndexOf(inputs);
        HashSet<string> together = new(StringComparer.Ordinal);
        foreach (string type in types)
        {
            together.Add(type);
            if (index.ByName.TryGetValue(type, out int d)) together.UnionWith(index.Ancestors(d));
        }
        return together;
    }

    /// <summary>
    /// THE TYPES A CLOSED IMAGE MAKES (rapid type analysis): every descriptor
    /// something in it names, but for the two names that make nothing -- a
    /// descriptor's own self word, and the entries of a descriptor's display
    /// and interface list, which name its ancestors to be asked about and
    /// never to be stamped with. An object has a type only by a store of its
    /// descriptor's method table, and that address comes from a relocation
    /// to the descriptor: a code relocation for an allocation, a box, a
    /// shared generic copy's table entry (TypeContext, a data relocation of
    /// its own), a data relocation for a static object or a string laid
    /// down whole. The allocator takes a byte count; a `with` stamps its
    /// static type by name; nothing in the runtime or the library writes a
    /// descriptor word it read out of another descriptor (it reads them for
    /// type tests only). Counting every other name -- a type test, typeof,
    /// an array's element descriptor -- is only more types.
    ///
    /// WHAT THE LINK MAY YET COMPILE AGAIN counts too: each unit's IR as the
    /// late passes found it (IrUnitCodec.Snapshot), whose every symbol a
    /// function names is in its record's references. A late pass that took
    /// an allocation out of the object (ScalarObjects) may leave it in when
    /// the link runs them again with other facts; the region hints are of
    /// that IR, and name its sites.
    ///
    /// For a closed image only: a shared object, or an image something
    /// outside it creates objects in, makes what no relocation here names.
    /// </summary>
    public sealed class Made
    {
        public readonly HashSet<string> Descriptors;
        /// <summary>How many descriptors the image defines by name (an interface's is none: no object is stamped with one).</summary>
        public int Defined;

        public Made() => Descriptors = new(StringComparer.Ordinal);
        private Made(HashSet<string> descriptors, int defined) { Descriptors = descriptors; Defined = defined; }

        /// <summary>The same types, counted afresh: one tally for each resolve that asks (the lifetimes', the regions').</summary>
        public Made Again() => new(Descriptors, Defined);
        /// <summary>Another tally of the same types, counted on another thread (Resolve), added to this one.</summary>
        public void Add(Made other)
        {
            Calls += other.Calls; Narrowed += other.Narrowed; Targets += other.Targets; Removed += other.Removed; ResolvedOnly += other.ResolvedOnly;
            Dropped.UnionWith(other.Dropped);
        }
        /// <summary>The virtual calls asked about, those that lost a target, the targets they had and those they lost, and those only this resolved.</summary>
        public int Calls, Narrowed, Targets, Removed, ResolvedOnly;
        /// <summary>The descriptors nothing makes that some call reached a slot of, each once.</summary>
        public readonly SortedSet<string> Dropped = new(StringComparer.Ordinal);

        public bool Contains(string descriptor) => Descriptors.Contains(descriptor);

        /// <summary>One line, for the region report.</summary>
        public string Summary() => Descriptors.Count + " of " + Defined
            + " descriptors made; " + Removed + " of " + Targets + " targets dropped from " + Narrowed + " of " + Calls
            + " virtual calls, " + ResolvedOnly + " resolved only so; " + Dropped.Count + " unmade types reached";
    }

    /// <summary>
    /// The descriptors <paramref name="inputs"/> make (Made), named by any
    /// relocation in them or by any function of <paramref name="archives"/>.
    /// </summary>
    public static Made MadeIn(List<(string Name, ObjectFile Object)> inputs, IReadOnlyDictionary<ObjectFile, IrArchive> archives,
        IReadOnlyDictionary<ObjectFile, HashSet<IrKey>>? reached = null)
        => IndexOf(inputs).MadeTypes(archives, reached);

    /// <summary>
    /// WHERE EACH METHOD IS HELD IN A METHOD TABLE: for every function some
    /// descriptor's slot names, each offset from where a method table begins
    /// (every base objects are stamped with) it lies at in any descriptor;
    /// null for one no descriptor holds. What a call that read its method out
    /// of a descriptor at one of those offsets may run (RegionSolver.Addressed).
    /// </summary>
    public static Func<string, IReadOnlyCollection<long>?> SlotsOf(List<(string Name, ObjectFile Object)> inputs)
    {
        Dictionary<string, HashSet<long>> slots = IndexOf(inputs).Slots();
        return method => slots.TryGetValue(method, out HashSet<long>? found) ? found : null;
    }

    /// <summary>
    /// WHAT A METHOD A DESCRIPTOR HOLDS MAY RUN ON (RegionTypes, a method
    /// called blind): whether an object stamped with a descriptor may be its
    /// `this` -- the descriptor holds it at a slot, or is or derives from one
    /// that does (null: no descriptor holds it, any); and whether an object
    /// of such a type may be one no allocation site in the IR made: one
    /// stamped in data, or by an object with no IR (<paramref name="archived"/>
    /// holds those with), which the region solvers know only as the unknown
    /// object or a constant (null: no descriptor holds it).
    /// </summary>
    public static (Func<string, string, bool?> MayBeThis, Func<string, bool?> MadeOutside) Receivers(
        List<(string Name, ObjectFile Object)> inputs, IReadOnlySet<ObjectFile> archived)
    {
        Index index = IndexOf(inputs);
        HashSet<string> outside = index.StampedOutside(archived);
        return ((method, table) => index.MayBeThis(method, table), method => index.MadeOutside(method, outside));
    }

    /// <summary>
    /// The methods a descriptor holds at its method slots, by its name: what
    /// an object stamped with it can run by a virtual call (RegionSolver's
    /// reachable types). Empty for a name no descriptor has.
    /// </summary>
    public static Func<string, IReadOnlyList<string>> MethodsOf(List<(string Name, ObjectFile Object)> inputs)
    {
        Index index = IndexOf(inputs);
        return table => index.MethodsOf(table);
    }

    // ONE INDEX A LINK: the descriptors, the functions and the method-table
    // offsets read from the objects once, for every question the link asks
    // of them (its virtual calls, then the catches' ancestry).
    private static (List<(string Name, ObjectFile Object)> Inputs, int Count, Index Index)? _last;

    private static Index IndexOf(List<(string Name, ObjectFile Object)> inputs)
    {
        if (_last is { } last && ReferenceEquals(last.Inputs, inputs) && last.Count == inputs.Count) return last.Index;
        Index index = new(inputs);
        _last = (inputs, inputs.Count, index);
        return index;
    }

    private sealed class Index
    {
        private readonly int _word;
        // Every descriptor definition: each global name once, every local one
        // (a closure's type, say) as the separate descriptor it is.
        private readonly List<(string Name, Section Section, long Offset, long Size)> _descriptors = new();
        // The object each descriptor is defined in: its reference map is a
        // local symbol of that object (Lowering.ReferenceMap).
        private readonly List<ObjectFile> _descriptorObjects = new();
        private readonly Dictionary<int, Symbol?> _maps = new();
        private readonly HashSet<string> _functions = new(StringComparer.Ordinal);
        private readonly HashSet<long> _bases = new();
        public readonly Dictionary<string, int> ByName = new(StringComparer.Ordinal);
        // How many descriptors carry each name: a local one may be several.
        private readonly Dictionary<string, int> _named = new(StringComparer.Ordinal);
        // Every definition of each name, in the order the objects define them.
        private readonly Dictionary<string, List<int>> _definitions = new(StringComparer.Ordinal);
        private readonly Dictionary<int, List<(long Offset, string Symbol, long Addend)>> _relocs = new();
        // The tables a descriptor's display and interface list point at are
        // data symbols of their own, not descriptors: found by name anywhere.
        private readonly Dictionary<string, (Section Section, long Offset, long Size)> _tables = new(StringComparer.Ordinal);
        private readonly Dictionary<int, HashSet<string>> _ancestry = new();
        // Which descriptors are each type or derive from it: every ancestry
        // turned round once, not every descriptor asked for every call.
        private Dictionary<string, List<int>>? _derived;
        private readonly List<(string Name, ObjectFile Object)> _inputs;
        private Made? _made;

        public Index(List<(string Name, ObjectFile Object)> inputs)
        {
            _inputs = inputs;
            _word = inputs.Any(input => TargetContract.IsLongMode(input.Object)) ? 8 : 4;
            HashSet<string> globalDescriptors = new(StringComparer.Ordinal);
            foreach (var input in inputs)
            {
                foreach (Symbol symbol in input.Object.Symbols)
                {
                    if (!symbol.IsDefined) continue;
                    if (symbol.IsFunction) { _functions.Add(symbol.Name); continue; }
                    if (symbol.Section!.Kind is SectionKind.Code or SectionKind.Note) continue;
                    _tables.TryAdd(symbol.Name, (symbol.Section, symbol.Offset, symbol.Size));
                    if (IsDescriptor(symbol.Name) && (!symbol.Global || globalDescriptors.Add(symbol.Name)))
                    {
                        _descriptors.Add((symbol.Name, symbol.Section, symbol.Offset, symbol.Size));
                        _descriptorObjects.Add(input.Object);
                    }
                }
                // WHERE METHOD TABLES BEGIN: the addend objects are stamped
                // with, by code and by data alike -- a string literal, a static
                // object laid down whole, is stamped in data -- which is past
                // the descriptor's words, its table, for every kind of object
                // (Lowering: a class's, an array's, a box's, a string's). Not
                // every addend into a descriptor: code reads a descriptor's own
                // words at addends of their own, and each tried as a base put
                // methods at offsets no object's table has them -- MoveNext at
                // slot 0, where `x.ToString()` of an object reads its method,
                // and every iterator was called with anything (1319).
                foreach (Section section in input.Object.Sections)
                    if (section.Kind != SectionKind.Note)
                        foreach (Relocation r in section.Relocs)
                            if (r.Addend == Head && IsDescriptor(r.Symbol)) _bases.Add(r.Addend);
            }
            for (int d = 0; d < _descriptors.Count; d++)
            {
                ByName.TryAdd(_descriptors[d].Name, d);
                _named[_descriptors[d].Name] = _named.GetValueOrDefault(_descriptors[d].Name) + 1;
                if (!_definitions.TryGetValue(_descriptors[d].Name, out List<int>? defined)) _definitions[_descriptors[d].Name] = defined = new();
                defined.Add(d);
            }
            if (Switches.TraceVirtuals)
            {
                Console.Error.WriteLine("virtual index: word " + _word + ", descriptors " + _descriptors.Count + ", functions " + _functions.Count
                    + ", tables " + _tables.Count + ", bases " + string.Join(",", _bases.Order()));
                foreach (var (name, section, offset, size) in _descriptors)
                    Console.Error.WriteLine("virtual descriptor " + name + " " + section.Name + "+" + offset + " size " + size);
            }
        }

        private List<(long Offset, string Symbol, long Addend)> Relocs(int d)
        {
            if (_relocs.TryGetValue(d, out var known)) return known;
            List<(long, string, long)> found = new();
            var at = _descriptors[d];
            foreach (Relocation r in at.Section.Relocs)
                if (r.Offset >= at.Offset && (at.Size == 0 || r.Offset < at.Offset + at.Size)) found.Add((r.Offset - at.Offset, r.Symbol, r.Addend));
            return _relocs[d] = found;
        }

        /// <summary>
        /// The descriptors the image makes (VirtualTargets.Made): named by a
        /// relocation anywhere -- every section of every input, code and data,
        /// with IR or without -- or by a function or a data item of a unit's
        /// IR, but not by a descriptor's own self word nor from inside a
        /// table its display or interface list points at. A table is found
        /// as Ancestors finds it, in the descriptor's own object first (a
        /// local table of one unit is not another's of the same name); one
        /// with no size is not left out, whose entries then count.
        /// A RELOCATION AGAINST A SECTION rather than a symbol -- another
        /// toolchain's way to a local symbol -- counts every descriptor
        /// defined in that section of that object: nothing says which.
        /// </summary>
        ///
        /// ONLY WHAT A CLOSED IMAGE KEEPS MAKES ANYTHING (`reached`, from
        /// IrReachability: each unit with IR, the symbols it keeps). A function
        /// the link drops never runs, and the types only it stamps are made by
        /// nobody: the standard library's own code made a Windows Forms
        /// collection for every program, and every IEnumerable's
        /// GetEnumerator reached that collection's, which kept its source
        /// (1311). Relocations inside a dropped function and a dropped
        /// function's or data item's IR name nothing made; everything else
        /// counts as before.
        public Made MadeTypes(IReadOnlyDictionary<ObjectFile, IrArchive> archives, IReadOnlyDictionary<ObjectFile, HashSet<IrKey>>? reached)
        {
            if (_made is not null) return _made;
            Made made = new() { Defined = _named.Count };
            int w = _word;
            Dictionary<string, Symbol> DefinedIn(ObjectFile obj) => OwnData(obj);
            // Per section, the ranges whose relocations make nothing: each
            // descriptor's inline display (its chain, itself among them), its
            // deep display and its interface list.
            Dictionary<Section, List<(long Start, long End)>> skipped = new();
            HashSet<string> tableNames = new(StringComparer.Ordinal);
            Dictionary<Section, List<string>> descriptorsIn = new();
            for (int d = 0; d < _descriptors.Count; d++)
            {
                var (name, section, offset, _) = _descriptors[d];
                if (!skipped.TryGetValue(section, out var inline)) skipped[section] = inline = new();
                inline.Add((offset, offset + InlineDisplayBytes));
                if (!descriptorsIn.TryGetValue(section, out List<string>? here)) descriptorsIn[section] = here = new();
                here.Add(name);
                foreach (var (at, symbol, _) in Relocs(d))
                {
                    if (at != DeepDisplayAt && at != InterfacesAt) continue;
                    tableNames.Add(symbol);
                    (Section Section, long Offset, long Size) t;
                    if (DefinedIn(_descriptorObjects[d]).TryGetValue(symbol, out Symbol? own)) t = (own.Section!, own.Offset, own.Size);
                    else if (!_tables.TryGetValue(symbol, out t)) continue;
                    if (t.Size <= 0) continue;
                    if (!skipped.TryGetValue(t.Section, out var ranges)) skipped[t.Section] = ranges = new();
                    ranges.Add((t.Offset, t.Offset + t.Size));
                }
            }
            // In order and run together, a table two descriptors share once.
            foreach (Section section in skipped.Keys.ToList())
            {
                List<(long Start, long End)> ranges = skipped[section];
                ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
                List<(long Start, long End)> merged = new();
                foreach (var range in ranges)
                    if (merged.Count > 0 && range.Start <= merged[^1].End) merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, range.End));
                    else merged.Add(range);
                skipped[section] = merged;
            }
            // Sorted by start; functions do not overlap, so the last start at
            // or before `at` is the only one that can hold it.
            static bool InsideAny(List<(long Start, long End)> ranges, long at)
            {
                int lo = 0, hi = ranges.Count - 1, found = -1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >>> 1;
                    if (ranges[mid].Start <= at) { found = mid; lo = mid + 1; }
                    else hi = mid - 1;
                }
                return found >= 0 && at < ranges[found].End;
            }
            static bool Inside(List<(long Start, long End)> ranges, long at)
            {
                int lo = 0, hi = ranges.Count - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >>> 1;
                    if (at < ranges[mid].Start) hi = mid - 1;
                    else if (at >= ranges[mid].End) lo = mid + 1;
                    else return true;
                }
                return false;
            }
            foreach (var (_, obj) in _inputs)
            {
                HashSet<IrKey>? kept = reached?.GetValueOrDefault(obj);
                IrArchive? its = kept is null ? null : archives.GetValueOrDefault(obj);
                foreach (Section section in obj.Sections)
                {
                    if (section.Kind == SectionKind.Note) continue;
                    List<(long Start, long End)>? ranges = skipped.GetValueOrDefault(section);
                    // The functions the unit's IR holds, by where they lie in
                    // the section: those the link drops make nothing, and
                    // those it keeps are counted by their IR below, which
                    // tells a descriptor only compared with from one stamped
                    // (IrArchiveEntry.ComparedOnly) -- their code's relocations
                    // do not. A function the late passes made after the IR
                    // was archived (a constant-specialised copy) is never in
                    // the IR, kept or not, and counts as before.
                    List<(long Start, long End)>? dropped = null;
                    if (kept is not null && its is not null)
                    {
                        foreach (Symbol symbol in obj.Symbols)
                            if (symbol.IsDefined && symbol.IsFunction && symbol.Size > 0 && ReferenceEquals(symbol.Section, section)
                                && its.Entries.ContainsKey(IrKey.OfFunction(symbol.Name)))
                                (dropped ??= new()).Add((symbol.Offset, symbol.Offset + symbol.Size));
                        dropped?.Sort((a, b) => a.Start.CompareTo(b.Start));
                    }
                    List<(long Start, long End)>? tokens = Tokens(obj, section);
                    foreach (Relocation r in section.Relocs)
                    {
                        if (dropped is not null && InsideAny(dropped, r.Offset)) continue;
                        if (tokens is not null && tokens.Any(t => r.Offset >= t.Start && r.Offset < t.End)) continue;
                        if (!IsDescriptor(r.Symbol))
                        {
                            if (r.Symbol.StartsWith('.'))
                                foreach (Section named in obj.Sections)
                                    if (named.Name == r.Symbol && descriptorsIn.TryGetValue(named, out List<string>? all))
                                        made.Descriptors.UnionWith(all);
                            continue;
                        }
                        if (ranges is not null && Inside(ranges, r.Offset)) continue;
                        made.Descriptors.Add(r.Symbol);
                    }
                }
            }
            foreach (var (owner, archive) in archives)
            {
                HashSet<IrKey>? kept = reached?.GetValueOrDefault(owner);
                foreach (IrArchiveEntry entry in archive.Entries.Values)
                {
                    // A function: every descriptor it names. A data item (and
                    // a shadow of another unit's descriptor): what it names,
                    // but itself, and nothing of a display or interface table.
                    bool function = entry.Key.Kind == IrKey.Function;
                    if (!function && entry.Key.Kind is not (IrKey.Data or IrKey.Shadow)) continue;
                    string own = entry.Key.Name;
                    if (own.StartsWith("tk_", StringComparison.Ordinal)) continue;
                    // Kept by its key (IrReachability keeps F: and D: records);
                    // a shadow (S:) is never a record it keeps, and counts.
                    if (kept is not null && entry.Key.Kind != IrKey.Shadow && !kept.Contains(entry.Key)) continue;
                    if (!function && tableNames.Contains(own)) continue;
                    foreach (string named in entry.References)
                        if (IsDescriptor(named) && (function || named != own)) made.Descriptors.Add(named);
                }
            }
            return _made = made;
        }

        public HashSet<string> ForeignAncestors()
        {
            HashSet<string> foreign = new(StringComparer.Ordinal);
            for (int d = 0; d < _descriptors.Count; d++)
                foreach (string up in Ancestors(d))
                    if (!ByName.ContainsKey(up)) foreign.Add(up);
            return foreign;
        }

        /// <summary>Every method any descriptor holds at a slot whose ancestry -- itself among it -- meets `types`.</summary>
        public HashSet<string> MethodsHeldBy(IReadOnlySet<string> types)
        {
            HashSet<string> held = new(StringComparer.Ordinal);
            // (A shared face among them, or an object stamped with one: any
            // instantiation is the type to a call, as Answers has it.)
            string[] faces = types.Where(type => SharedFace(type) is not null || type.Contains("__canon", StringComparison.Ordinal)).ToArray();
            for (int d = 0; d < _descriptors.Count; d++)
            {
                HashSet<string> ancestors = Ancestors(d);
                if (!ancestors.Overlaps(types) && !faces.Any(face => Answers(ancestors, face))
                    && !(ancestors.Any(up => up.Contains("__canon", StringComparison.Ordinal)) && types.Any(type => OfSharedFace(ancestors, type)))) continue;
                foreach (var (offset, symbol, addend) in Relocs(d))
                    if (addend == 0 && offset >= Head && _functions.Contains(symbol)) held.Add(symbol);
            }
            return held;
        }

        // Per descriptor name: the methods its slots hold, every descriptor of the name.
        private Dictionary<string, List<string>>? _held;

        public IReadOnlyList<string> MethodsOf(string table)
        {
            if (_held is null)
            {
                _held = new(StringComparer.Ordinal);
                for (int d = 0; d < _descriptors.Count; d++)
                {
                    string name = _descriptors[d].Name;
                    if (!_held.TryGetValue(name, out List<string>? list)) _held[name] = list = new();
                    foreach (var (offset, symbol, addend) in Relocs(d))
                        if (addend == 0 && offset >= Head && _functions.Contains(symbol)) list.Add(symbol);
                }
            }
            return _held.TryGetValue(table, out List<string>? methods) ? methods : Array.Empty<string>();
        }

        // Per function: the descriptors that hold it at a method slot.
        private Dictionary<string, List<int>>? _holders;

        private List<int>? HoldersOf(string method)
        {
            if (_holders is null)
            {
                _holders = new(StringComparer.Ordinal);
                for (int d = 0; d < _descriptors.Count; d++)
                    foreach (var (offset, symbol, addend) in Relocs(d))
                        if (addend == 0 && offset >= Head && _functions.Contains(symbol))
                        {
                            if (!_holders.TryGetValue(symbol, out List<int>? list)) _holders[symbol] = list = new();
                            if (list.Count == 0 || list[^1] != d) list.Add(d);
                        }
            }
            return _holders.GetValueOrDefault(method);
        }

        public bool? MayBeThis(string method, string table)
        {
            if (HoldersOf(method) is not { } holders) return null;
            foreach (int h in holders)
                if (_descriptors[h].Name == table || IsA(table, _descriptors[h].Name) != false) return true;
            return false;
        }

        /// <summary>The descriptors stamped where no site of the IR is: in a section of data, or in any section of an object with no IR.</summary>
        public HashSet<string> StampedOutside(IReadOnlySet<ObjectFile> archived)
        {
            HashSet<string> outside = new(StringComparer.Ordinal);
            foreach (var (_, obj) in _inputs)
                foreach (Section section in obj.Sections)
                    if (section.Kind != SectionKind.Note && (section.Kind != SectionKind.Code || !archived.Contains(obj)))
                    {
                        List<(long Start, long End)>? tokens = Tokens(obj, section);
                        foreach (Relocation r in section.Relocs)
                            if (r.Addend > 0 && IsDescriptor(r.Symbol) && !(tokens is not null && tokens.Any(t => r.Offset >= t.Start && r.Offset < t.End)))
                                outside.Add(r.Symbol);
                    }
            return outside;
        }

        /// <summary>
        /// WHERE A SECTION HOLDS CONTEXT TOKENS (Lowering.ContextToken, "tk_"):
        /// a header naming a class's methods, handed to that class's statics
        /// as their context and never called through. No object of the class,
        /// and so not one it makes or one stamped outside the IR.
        /// </summary>
        private static List<(long Start, long End)>? Tokens(ObjectFile obj, Section section)
        {
            List<(long, long)>? found = null;
            foreach (Symbol symbol in obj.Symbols)
                if (symbol.IsDefined && ReferenceEquals(symbol.Section, section) && symbol.Name.StartsWith("tk_", StringComparison.Ordinal))
                    (found ??= new()).Add((symbol.Offset, symbol.Offset + Math.Max(symbol.Size, 1)));
            return found;
        }

        public bool? MadeOutside(string method, HashSet<string> outside)
        {
            if (HoldersOf(method) is not { } holders) return null;
            foreach (string stamped in outside)
                foreach (int h in holders)
                    if (stamped == _descriptors[h].Name || IsA(stamped, _descriptors[h].Name) != false)
                    {
                        if (Switches.TraceVirtuals)
                            Console.Error.WriteLine("virtual made outside " + method + ": " + stamped + " as " + _descriptors[h].Name
                                + " (" + (stamped == _descriptors[h].Name ? "itself" : IsA(stamped, _descriptors[h].Name)?.ToString() ?? "unknown")
                                + ", named " + _named.GetValueOrDefault(stamped) + ")");
                        return true;
                    }
            return false;
        }

        private Dictionary<string, HashSet<long>>? _slots;

        public Dictionary<string, HashSet<long>> Slots()
        {
            if (_slots is not null) return _slots;
            Dictionary<string, HashSet<long>> slots = new(StringComparer.Ordinal);
            for (int d = 0; d < _descriptors.Count; d++)
                foreach (var (offset, symbol, addend) in Relocs(d))
                {
                    if (addend != 0 || offset < Head || !_functions.Contains(symbol)) continue;
                    foreach (long b in _bases)
                        if (offset >= b)
                        {
                            if (!slots.TryGetValue(symbol, out HashSet<long>? at)) slots[symbol] = at = new();
                            at.Add(offset - b);
                        }
                }
            return _slots = slots;
        }

        // What each object defines, by name, for its descriptors' tables.
        private readonly Dictionary<ObjectFile, Dictionary<string, Symbol>> _ownData = new();
        private Dictionary<string, Symbol> OwnData(ObjectFile obj)
        {
            if (_ownData.TryGetValue(obj, out var known)) return known;
            Dictionary<string, Symbol> names = new(StringComparer.Ordinal);
            foreach (Symbol symbol in obj.Symbols) if (symbol.IsDefined && !symbol.IsFunction) names.TryAdd(symbol.Name, symbol);
            return _ownData[obj] = names;
        }

        // A DESCRIPTOR'S TABLES ARE ITS OWN OBJECT'S FIRST: a display or an
        // interface list is local to the unit that laid the descriptor down,
        // and a local descriptor two units define is each unit's -- read by
        // name anywhere, every definition had the first unit's ancestry.
        private IEnumerable<string> TableEntries(int d, string table)
        {
            (Section Section, long Offset, long Size) at;
            if (OwnData(_descriptorObjects[d]).TryGetValue(table, out Symbol? own)) at = (own.Section!, own.Offset, own.Size);
            else if (!_tables.TryGetValue(table, out at)) yield break;
            foreach (Relocation r in at.Section.Relocs)
                if (r.Offset >= at.Offset && (at.Size == 0 || r.Offset < at.Offset + at.Size)) yield return r.Symbol;
        }

        public HashSet<string> Ancestors(int d)
        {
            if (_ancestry.TryGetValue(d, out HashSet<string>? known)) return known;
            HashSet<string> found = new(StringComparer.Ordinal) { _descriptors[d].Name };
            Stack<int> pending = new();
            pending.Push(d);
            while (pending.Count > 0)
            {
                int at = pending.Pop();
                foreach (var (offset, symbol, _) in Relocs(at))
                {
                    // Its inline display's entries are its ancestors; its deep
                    // display and its interface list name more.
                    IEnumerable<string> ups = offset >= 0 && offset < InlineDisplayBytes ? new[] { symbol }
                        : offset == DeepDisplayAt || offset == InterfacesAt ? TableEntries(at, symbol) : Array.Empty<string>();
                    foreach (string up in ups)
                        if ((up.StartsWith("t_", StringComparison.Ordinal) || up.StartsWith("i_", StringComparison.Ordinal)) && found.Add(up)
                            && ByName.TryGetValue(up, out int upper))
                            pending.Push(upper);
                }
            }
            return _ancestry[d] = found;
        }

        /// <summary>
        /// Whether an object stamped with <paramref name="descriptor"/> is a
        /// <paramref name="type"/>: true, false, or null where it cannot say.
        /// </summary>
        //
        // A NAME DEFINED MORE THAN ONCE IS EACH OF ITS DEFINITIONS': a local
        // descriptor -- a method group's delegate type, a closure's -- that
        // two units each lay down, one of which a static delegate stamps in
        // data. Its stamp is one of them: the type if any of them is, not if
        // none is. Taken for unknown, it was "may be" of every type, and as
        // stamped outside the IR it made every method a descriptor holds one
        // an object made outside may run: the reachable types narrowed none
        // of the compiler's own 25,409 virtual calls.
        public bool? IsA(string descriptor, string type)
        {
            if (type == "t_object") return true;
            if (!_definitions.TryGetValue(descriptor, out List<int>? definitions)) return null;
            bool? answer = false;
            foreach (int d in definitions)
            {
                bool? one = IsA(d, descriptor, type);
                if (one == true) return true;
                if (one is null) answer = null;
            }
            return answer;
        }

        private bool? IsA(int d, string descriptor, string type)
        {
            if (Ancestors(d).Contains(type)) return true;
            // A shared generic's face is each instantiation of the generic
            // (Targets): a Func<string> lambda is a Func<__canon> to the one
            // body Lazy<T> shares, which calls its factory through that face.
            if (SharedFace(type) is string generic && Ancestors(d).Any(up => up.StartsWith(generic, StringComparison.Ordinal))) return true;
            // And the other way: an object a shared copy made is stamped with
            // that copy's descriptor -- `t_List$0024__canon` for FindAll's new
            // list -- and may be any instantiation the copy stands for, so a
            // concrete face of the same generic (ICollection<Node>) may be one
            // of its: not known, never no.
            if (Ancestors(d).Prepend(descriptor).Any(up => SharedFace(up) is string shared && type.StartsWith(shared, StringComparison.Ordinal))) return null;
            // A box's or a string's system interfaces are in no table of it.
            return MayAnswer(descriptor, type) ? null : false;
        }

        // Each definition of the name holding the same method there, that
        // one (IsA); else none can be said.
        public string? MethodAt(string descriptor, long offset)
        {
            if (!_definitions.TryGetValue(descriptor, out List<int>? definitions)) return null;
            string? method = null;
            foreach (int d in definitions)
            {
                string? one = null;
                foreach (var (at, symbol, addend) in Relocs(d))
                    if (at == offset) { one = addend == 0 && _functions.Contains(symbol) ? symbol : null; break; }
                if (one is null || method is not null && method != one) return null;
                method = one;
            }
            return method;
        }

        /// <summary>
        /// Whether the word <paramref name="offset"/> bytes into an object
        /// stamped with <paramref name="descriptor"/> at <paramref name="at"/>
        /// is one the collector never reads as a reference (null: any word of
        /// it). The collector's rules (Gc.ScanBlockWithin) and its own checks
        /// first: the stamp is where the method table begins, and the
        /// descriptor names itself. An array of numbers or a string holds
        /// none; an instance holds one only where its reference map says. No
        /// answer -- more than one descriptor by the name, bytes not here --
        /// is false.
        /// </summary>
        public bool HoldsNoReference(string descriptor, long at, long? offset)
        {
            int w = _word;
            if (at != Head || _named.GetValueOrDefault(descriptor) != 1 || !ByName.TryGetValue(descriptor, out int d)) return false;
            var (_, section, start, _) = _descriptors[d];
            List<(long Offset, string Symbol, long Addend)> relocs = Relocs(d);
            // A whole descriptor, as the collector checks it: the mark.
            if (Word32(section, start + MarkAt) is not long mark || (uint)mark != DescriptorLayout.MarkValue) return false;
            if (Word32(section, start + FlagsAt) is not long flags) return false;
            if ((flags & 1) != 0)
                return (flags & 2) != 0 || Word32(section, start + GcFlagsAt) is long gc && (gc & 1) == 0;
            int mapAt = relocs.FindIndex(r => r.Offset == RefMapAt);
            if (mapAt < 0) return true;
            if (offset is not long o || relocs[mapAt].Addend != 0) return false;
            if (o % w != 0) return true;
            if (!_maps.TryGetValue(d, out Symbol? map))
                _maps[d] = map = _descriptorObjects[d].Symbols.FirstOrDefault(s => s.IsDefined && s.Name == relocs[mapAt].Symbol);
            // The map's 32-bit units (DescriptorLayout): its count, then the bits.
            if (map is null || Word32(map.Section!, map.Offset) is not long words) return false;
            long word = o / w;
            if (word >= words || Word32(map.Section!, map.Offset + (1 + word / 32) * DescriptorLayout.WordBytes) is not long bits) return false;
            return ((bits >> (int)(word % 32)) & 1) == 0;
        }

        // A 32-bit metadata word of a section's bytes (DescriptorLayout), unsigned; null when not here.
        private static long? Word32(Section section, long at)
        {
            Span<byte> bytes = stackalloc byte[4];
            if (!section.ReadAt(at, bytes)) return null;
            return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        }


        /// <summary>
        /// The functions a virtual call reaches; empty when no object of the
        /// type exists, or none of them fills the slot; null when a slot holds
        /// what is not code here (a symbol defined elsewhere, data, an
        /// addend). A DESCRIPTOR THAT LEAVES THE SLOT EMPTY runs nothing
        /// there: an abstract class's (no object of it is made), a box asked
        /// for a system interface it does not answer (MayAnswer: IEquatable of
        /// an enum), an interface's descriptor-less implementors. A call on
        /// one of its objects would jump to nothing; that none does is the
        /// program's type safety. Left unresolved, one such call made every
        /// method a descriptor names a root (RegionSolver.Addressed).
        /// </summary>
        private Dictionary<string, List<int>>? _instantiations;

        /// <summary>Every descriptor that is some instantiation of `generic` (a name up to its first type argument), whatever its arguments.</summary>
        private List<int> Instantiations(string generic)
        {
            // Asked from several threads at once (Resolve): the one table
            // that still grows once the index is whole, so under its lock.
            lock (_instantiationsGate)
            {
                _instantiations ??= new(StringComparer.Ordinal);
                if (_instantiations.TryGetValue(generic, out List<int>? known)) return known;
                HashSet<int> found = new();
                foreach ((string type, List<int> under) in _derived!)
                    if (type.StartsWith(generic, StringComparison.Ordinal)) found.UnionWith(under);
                return _instantiations[generic] = found.Order().ToList();
            }
        }
        private readonly object _instantiationsGate = new();

        /// <summary>
        /// Everything Targets reads made now, on this thread: each
        /// descriptor's relocations and ancestry, the types turned round
        /// (_derived) and the shared faces' families. After it, Targets only
        /// reads the index (but Instantiations, which locks), and may be
        /// asked from many threads at once.
        /// </summary>
        public void Whole()
        {
            Derived();
            for (int d = 0; d < _descriptors.Count; d++) Relocs(d);
            foreach (int _ in OfSharedFaces("")) { }
        }

        private Dictionary<string, List<int>> Derived()
        {
            if (_derived is not null) return _derived;
            Dictionary<string, List<int>> derived = new(StringComparer.Ordinal);
            for (int d = 0; d < _descriptors.Count; d++)
                foreach (string type in Ancestors(d))
                {
                    if (!derived.TryGetValue(type, out List<int>? list)) derived[type] = list = new();
                    list.Add(d);
                }
            return _derived = derived;
        }

        private Dictionary<string, List<int>>? _ofSharedFaces;

        /// <summary>Every descriptor one of whose ancestors is a shared face of a generic `declaring` is an instantiation of.</summary>
        private IEnumerable<int> OfSharedFaces(string declaring)
        {
            if (_ofSharedFaces is null)
            {
                _ofSharedFaces = new(StringComparer.Ordinal);
                foreach ((string type, List<int> under) in _derived!)
                    if (SharedFace(type) is string family)
                    {
                        if (!_ofSharedFaces.TryGetValue(family, out List<int>? list)) _ofSharedFaces[family] = list = new();
                        list.AddRange(under);
                    }
            }
            foreach ((string family, List<int> under) in _ofSharedFaces)
                if (declaring.StartsWith(family, StringComparison.Ordinal))
                    foreach (int d in under) yield return d;
        }

        public string[]? Targets(string declaring, long slot, Made? made = null, string? within = null, Func<string, bool>? elsewhere = null)
        {
            Derived();
            bool everyType = declaring == "t_object";
            IEnumerable<int> reaching = everyType ? Enumerable.Range(0, _descriptors.Count)
                : _derived!.TryGetValue(declaring, out List<int>? derived) ? derived : Enumerable.Empty<int>();
            // And every type that answers the interface outside its table
            // (MayAnswer): a box and the string their system interfaces, an
            // array its sequence faces, the array's walker IEnumerator<T> --
            // none of which its ancestry (_derived) lists.
            if (!everyType && AnsweredOutsideTables(declaring))
                reaching = reaching.Union(Enumerable.Range(0, _descriptors.Count).Where(d => MayAnswer(_descriptors[d].Name, declaring)));
            // A SHARED GENERIC'S FACE -- `i_Func$0024__canon`, through which the
            // one body every reference instantiation of Lazy<T> runs calls its
            // factory -- is called on objects of every instantiation of that
            // generic: a lambda written as a Func<string> names i_Func$0024string
            // among what it is, never the shared face, and no call made through
            // that face reached it -- what it stored outlived nothing, and its
            // region was given back under it.
            if (!everyType && SharedFace(declaring) is string generic)
                reaching = reaching.Union(Instantiations(generic));
            // AND AN OBJECT SHARED CODE MADE (OfSharedFace): stamped with the
            // shared face of a generic the declaring type is an instantiation
            // of, it may be any of them -- Holder<__canon> made for a
            // Holder<string> is called as a HolderBase<string>.
            if (!everyType)
                reaching = reaching.Union(OfSharedFaces(declaring));
            // ONLY THE RECEIVER'S OWN CLASS AND WHAT DERIVES FROM IT, where the
            // unit knew it (a parameter declared as a class, Escape.VirtualCallee):
            // a List's GetEnumerator through IEnumerable is the List's, not
            // every iterator's in the program. A class no descriptor is or
            // derives from has no objects, and the call reaches nothing.
            if (within is not null)
            {
                HashSet<int> below = _derived!.TryGetValue(within, out List<int>? under) ? new(under) : new();
                below.UnionWith(OfSharedFaces(within));
                reaching = reaching.Where(below.Contains);
                everyType = false;
            }
            HashSet<string> targets = new(StringComparer.Ordinal);
            bool any = everyType, resolved = true;
            // What every descriptor would give, for the report: the targets
            // of those nothing makes, and whether they alone left it unresolved.
            HashSet<string>? unmade = made is null ? null : new(StringComparer.Ordinal);
            bool resolvedAll = true;
            foreach (int descriptor in reaching)
            {
                // ONLY WHAT IS MADE (Made): an object of a type no
                // relocation stamps does not exist in a closed image, and
                // what its descriptor holds is run on none.
                bool exists = made is null || made.Contains(_descriptors[descriptor].Name);
                if (exists) any = true;
                if (Switches.TraceVirtuals)
                    Console.Error.WriteLine("virtual   " + declaring + "+" + slot + " reaches " + _descriptors[descriptor].Name + (exists ? "" : " (never made)") + " relocs "
                        + string.Join(" ", Relocs(descriptor).Select(r => r.Offset + ":" + r.Symbol + (r.Addend == 0 ? "" : "+" + r.Addend))));
                foreach (var (offset, symbol, addend) in Relocs(descriptor))
                    if (_bases.Contains(offset - slot))
                    {
                        bool code = addend == 0 && (_functions.Contains(symbol) || elsewhere?.Invoke(symbol) == true);
                        if (!exists)
                        {
                            unmade!.Add(symbol);
                            if (!code) resolvedAll = false;
                            made!.Dropped.Add(_descriptors[descriptor].Name);
                            continue;
                        }
                        if (!code) resolved = false;
                        targets.Add(symbol);
                    }
            }
            if (made is not null)
            {
                made.Calls++;
                unmade!.ExceptWith(targets);
                made.Targets += targets.Count + unmade.Count;
                if (unmade.Count > 0) { made.Narrowed++; made.Removed += unmade.Count; }
                if (resolved && !resolvedAll) made.ResolvedOnly++;
            }
            // No object of the type exists, or none fills the slot: the call
            // runs nothing.
            if (!any) return Array.Empty<string>();
            return resolved ? targets.Order(StringComparer.Ordinal).ToArray() : null;
        }
    }
}
