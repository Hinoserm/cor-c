using System.Text;
using Corsac.Lang.Elf;
using Corsac.Lang.Ir;

namespace Corsac.Lang.Lto;

/// <summary>
/// WHAT A UNIT SAYS OF ITS FUNCTIONS' ARGUMENTS, for the link to judge over
/// every unit together (ArgumentSolver): each function's parameters -- their
/// kinds, which it reads, how much of it a known value would fold away --
/// and each call it makes, with what stands in each argument's place: a
/// constant, an address, the caller's own parameter handed on, or a value
/// nothing here can name. A parameter every caller in the whole program
/// gives the one constant is no parameter; one a caller here gives a
/// constant the function branches on is a version of the function worth
/// having. No unit can say either alone: the calls are in other units.
///
/// The shape of the regions' hints (RegionHints): made from the IR the link
/// gets -- the module as the late passes find it, before they run, so what
/// is said here is said of the calls the link's own run of those passes
/// starts from -- written into the unit's object beside that IR in a
/// section of its own, read by the link, never changed by it, and sorted
/// throughout so the bytes are the unit's and not the order its functions
/// were met in.
/// </summary>
public sealed class ArgumentHints
{
    public const string SectionName = ".corsac.arguments";
    public const int MaximumBytes = 64 * 1024 * 1024;
    private const uint Magic = 0x47524143; // "CARG"
    // One layout, 0, until a release.
    private const int Version = 0;

    public static void Attach(ObjectFile obj, byte[] written)
    {
        if (obj.Sections.Any(section => section.Name == SectionName)) throw new ElfFormatException("Duplicate argument hints");
        Section section = new(SectionName, SectionKind.Note);
        section.Bytes.AddRange(written);
        obj.Sections.Add(section);
    }

    /// <summary>
    /// A unit's hints, READ WHERE THE LINK LEFT THEM (ElfReader.LeftInFile),
    /// through the section's stream. Read as the section's bytes they were
    /// brought into memory, where a section stays once it is there, and
    /// copied into one array besides: 125 MB of the compiler's own link held
    /// from its first phase to its last, for hints it reads once.
    /// </summary>
    public static ArgumentHints? Read(ObjectFile obj)
    {
        Section[] sections = obj.Sections.Where(section => section.Name == SectionName).ToArray();
        if (sections.Length == 0) return null;
        // Read before the link takes the units' sections (Section.HandOver): one handed over has no bytes to read.
        if (sections.Length != 1 || sections[0].HandedOver is not null || sections[0].Size > MaximumBytes) throw new ElfFormatException("Invalid argument hint section");
        int total = sections[0].Size;
        try
        {
            using Stream stream = sections[0].OpenRead();
            using BinaryReader reader = new(stream);
            if (reader.ReadUInt32() != Magic || reader.ReadInt32() != Version) throw new ElfFormatException("Unsupported argument hints");
            ArgumentHints hints = Read(reader, total);
            if (stream.Position != total) throw new ElfFormatException("Trailing argument hint data");
            return hints;
        }
        catch (EndOfStreamException) { throw new ElfFormatException("Truncated argument hints"); }
    }

    public byte[] Write()
    {
        using MemoryStream stream = new();
        using (BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(Version);
            Write(writer);
        }
        return stream.ToArray();
    }

    /// <summary>Each function the unit defines, by its label.</summary>
    public SortedDictionary<string, ArgumentFunction> Functions { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Every function whose address the unit's code or data takes: one of
    /// these is called through a word by callers nobody names, and keeps
    /// its parameters as they are unless every call through its slot is
    /// known (a virtual one's, judged by the slot's whole family).
    /// </summary>
    public SortedSet<string> Addressed { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Every function a descriptor of the unit's holds in a slot: called
    /// through the slot by whatever calls the slot, which the link knows
    /// only where it knows every such call (the slot's virtual name, and
    /// the image closed).
    /// </summary>
    public SortedSet<string> Slotted { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// How many arguments each call passes that the unit makes, in this
    /// code's own convention (not a native call's), through an
    /// address it could name by no function and no slot (Sys.Call of a
    /// word, a table's word: what is neither a cell's nor a parameter's,
    /// CellCalls and ParamCalls, nor a slot's read raw, which is a call
    /// through the slot: ArgumentSummary.RawSlot). Such a call may
    /// reach a function whose address is taken -- which is never judged
    /// (ArgumentSolver: addressed) -- or one held in a slot whose word was
    /// read raw, of as many parameters as the call passes arguments or
    /// fewer: an argument is one operand, and a callee of fewer reads as
    /// many as it has (Sys.Call passes its overload's words to a method of
    /// as many or fewer). A slot's family of more parameters than every
    /// such call passes is reached by none of them.
    /// </summary>
    public SortedSet<int> Unnamed { get; } = new();

    /// <summary>
    /// THE UNNAMED CALLS WHOSE TARGET IS A STATIC CELL'S WORD (a static field,
    /// `s_...`, read whole and called: the runtime's hooks), by the cell,
    /// with how many arguments each passes. A cell written, in every unit,
    /// with nothing but numbers and addresses the code names (CellsWritten
    /// says where it is not), and whose address nothing takes, holds no word
    /// read out of a descriptor: a call through it reaches only functions
    /// whose address is taken, which keep their parameters (Addressed).
    /// </summary>
    public SortedDictionary<string, SortedSet<int>> CellCalls { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The static cells (`s_...`) the unit writes with a value it cannot say
    /// is a number or a named address, or whose address it uses otherwise
    /// than to read or write the cell itself (a copy of it, an argument, a
    /// word of its data): what such a cell holds, nothing here knows.
    /// </summary>
    public SortedSet<string> CellsWritten { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The static cells the unit writes with a parameter's value handed in,
    /// by cell, each with the parameters (`k:function`): such a cell holds a
    /// named address where every call of the function passes one there, or
    /// a number (ArgumentSolver, through the callers' own parameters too).
    /// </summary>
    public SortedDictionary<string, SortedSet<string>> CellParams { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The unnamed calls whose target is a parameter's value handed in, by
    /// the parameter (`k:function`), with how many arguments each passes:
    /// one where every call of the function passes a number or a named
    /// address there reaches only functions whose address is taken.
    /// </summary>
    public SortedDictionary<string, SortedSet<int>> ParamCalls { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The slots of every type whose descriptor the unit names (Module.
    /// TypeSlots), by descriptor name, in bytes from a method table's start.
    /// </summary>
    public SortedDictionary<string, SortedSet<long>> TypeSlots { get; } = new(StringComparer.Ordinal);

    public bool IsEmpty => TypeSlots.Count == 0 && Functions.Count == 0 && Addressed.Count == 0 && Slotted.Count == 0 && Unnamed.Count == 0
        && CellCalls.Count == 0 && CellsWritten.Count == 0 && CellParams.Count == 0 && ParamCalls.Count == 0;

    /// <remarks>
    /// EVERY NAME ONCE: a table of the names first, then everything else
    /// naming them by their place in it. A callee's name is said at every
    /// call of it, a hundred characters of mangling each time; the link,
    /// reading every unit's hints at once, holds each name once for all of
    /// them (interned as it reads the table).
    /// </remarks>
    internal void Write(BinaryWriter output)
    {
        using MemoryStream body = new();
        using BinaryWriter writer = new(body, Encoding.UTF8, leaveOpen: true);
        Dictionary<string, int> places = new(StringComparer.Ordinal);
        List<string> table = new();
        void Text(string text)
        {
            if (!places.TryGetValue(text, out int place)) { places[text] = place = table.Count; table.Add(text); }
            writer.Write(place);
        }
        WriteBody();
        writer.Flush();
        output.Write(table.Count);
        foreach (string name in table)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(name);
            output.Write(bytes.Length);
            output.Write(bytes);
        }
        output.Write(body.GetBuffer(), 0, (int)body.Length);
        return;

        void WriteBody()
        {
            writer.Write(Functions.Count);
            foreach ((string name, ArgumentFunction f) in Functions)
            {
                Text(name);
                writer.Write((byte)((f.Fixed ? 1 : 0) | (f.Recursive ? 2 : 0) | (f.Copies ? 4 : 0)));
                writer.Write(f.Size);
                writer.Write(f.Kinds.Length);
                for (int k = 0; k < f.Kinds.Length; k++)
                {
                    writer.Write((byte)f.Kinds[k]);
                    writer.Write(f.Reads[k]);
                    writer.Write(f.Folds[k]);
                    writer.Write((byte)f.Shapes[k]);
                    writer.Write((byte)(f.Fields[k]?.Length ?? 0));
                    foreach (int offset in f.Fields[k] ?? Array.Empty<int>()) writer.Write(offset);
                }
                writer.Write(f.Calls.Count);
                foreach (ArgumentCall call in f.Calls)
                {
                    Text(call.Callee);
                    writer.Write(call.Depth);
                    writer.Write(call.Count);
                    writer.Write(call.ByValue);
                    writer.Write(call.Arguments.Length);
                    foreach (ArgumentValue value in call.Arguments)
                    {
                        writer.Write((byte)value.Kind);
                        switch (value.Kind)
                        {
                            case ArgumentValueKind.Constant: writer.Write(value.Number); break;
                            case ArgumentValueKind.Address: Text(value.Symbol!); writer.Write(value.Number); break;
                            case ArgumentValueKind.Parameter: writer.Write((int)value.Number); break;
                        }
                    }
                }
            }
            writer.Write(Addressed.Count);
            foreach (string name in Addressed) Text(name);
            writer.Write(Slotted.Count);
            foreach (string name in Slotted) Text(name);
            writer.Write(Unnamed.Count);
            foreach (int count in Unnamed) writer.Write(count);
            void Counted(SortedDictionary<string, SortedSet<int>> calls)
            {
                writer.Write(calls.Count);
                foreach ((string name, SortedSet<int> counts) in calls)
                {
                    Text(name);
                    writer.Write(counts.Count);
                    foreach (int count in counts) writer.Write(count);
                }
            }
            Counted(CellCalls);
            writer.Write(CellsWritten.Count);
            foreach (string name in CellsWritten) Text(name);
            writer.Write(CellParams.Count);
            foreach ((string cell, SortedSet<string> parameters) in CellParams)
            {
                Text(cell);
                writer.Write(parameters.Count);
                foreach (string parameter in parameters) Text(parameter);
            }
            Counted(ParamCalls);
            writer.Write(TypeSlots.Count);
            foreach ((string type, SortedSet<long> slots) in TypeSlots)
            {
                Text(type);
                writer.Write(slots.Count);
                foreach (long slot in slots) writer.Write(slot);
            }
        }
    }

    internal static ArgumentHints Read(BinaryReader reader, long total)
    {
        Stream stream = reader.BaseStream;
        int Count(int each)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > (total - stream.Position) / each) throw new ElfFormatException("Invalid argument hint count");
            return count;
        }
        // The names, each interned: every unit's hints share one of each.
        string[] names = new string[Count(5)];
        for (int i = 0; i < names.Length; i++)
        {
            int length = reader.ReadInt32();
            // (No bound but the section's: a generic copy's name, or a
            // version's of one, has no length a reader may assume.)
            if (length < 1 || length > total - stream.Position) throw new ElfFormatException("Invalid argument hint text");
            string text = Encoding.UTF8.GetString(reader.ReadBytes(length));
            if (text.Contains('\0')) throw new ElfFormatException("Invalid argument hint text");
            names[i] = string.IsInterned(text) ?? string.Intern(text);
        }
        string Text()
        {
            int place = reader.ReadInt32();
            if (place < 0 || place >= names.Length) throw new ElfFormatException("Invalid argument hint name");
            return names[place];
        }
        ArgumentHints hints = new();
        for (int i = Count(14); i > 0; i--)
        {
            string name = Text();
            byte flags = reader.ReadByte();
            if (flags > 7) throw new ElfFormatException("Invalid argument hint flags");
            int size = reader.ReadInt32();
            int parameters = Count(11);
            ArgumentFunction f = new(parameters) { Fixed = (flags & 1) != 0, Recursive = (flags & 2) != 0, Copies = (flags & 4) != 0, Size = size };
            for (int k = 0; k < parameters; k++)
            {
                byte kind = reader.ReadByte();
                if (kind > (byte)ArgumentKind.Float) throw new ElfFormatException("Invalid argument hint kind");
                f.Kinds[k] = (ArgumentKind)kind;
                f.Reads[k] = reader.ReadInt32();
                f.Folds[k] = reader.ReadInt32();
                byte shape = reader.ReadByte();
                if (shape > (byte)ArgumentShape.Written) throw new ElfFormatException("Invalid argument hint shape");
                f.Shapes[k] = (ArgumentShape)shape;
                byte fields = reader.ReadByte();
                if (fields > ArgumentFunction.MostFields) throw new ElfFormatException("Invalid argument hint fields");
                if (fields > 0)
                {
                    int[] offsets = new int[fields];
                    for (int o = 0; o < fields; o++)
                    {
                        offsets[o] = reader.ReadInt32();
                        if (offsets[o] < 0 || o > 0 && offsets[o] <= offsets[o - 1]) throw new ElfFormatException("Invalid argument hint fields");
                    }
                    f.Fields[k] = offsets;
                }
            }
            for (int c = Count(13); c > 0; c--)
            {
                string callee = Text();
                byte depth = reader.ReadByte();
                int sites = reader.ReadInt32();
                if (sites < 1) throw new ElfFormatException("Invalid argument hint call count");
                ulong byValue = reader.ReadUInt64();
                ArgumentValue[] arguments = new ArgumentValue[Count(1)];
                for (int a = 0; a < arguments.Length; a++)
                {
                    byte kind = reader.ReadByte();
                    arguments[a] = (ArgumentValueKind)kind switch
                    {
                        ArgumentValueKind.Unknown => default,
                        ArgumentValueKind.Constant => ArgumentValue.Of(reader.ReadInt64()),
                        ArgumentValueKind.Address => ArgumentValue.At(Text(), reader.ReadInt64()),
                        ArgumentValueKind.Parameter => ArgumentValue.Passed(reader.ReadInt32()),
                        _ => throw new ElfFormatException("Invalid argument hint value"),
                    };
                    if (arguments[a].Kind == ArgumentValueKind.Parameter && (arguments[a].Number < 0 || arguments[a].Number >= parameters))
                        throw new ElfFormatException("Invalid argument hint parameter");
                }
                f.Calls.Add(new ArgumentCall(callee, depth, sites, arguments) { ByValue = byValue });
            }
            if (!hints.Functions.TryAdd(name, f)) throw new ElfFormatException("Duplicate argument hint function");
        }
        for (int i = Count(4); i > 0; i--) hints.Addressed.Add(Text());
        for (int i = Count(4); i > 0; i--) hints.Slotted.Add(Text());
        for (int i = Count(4); i > 0; i--)
        {
            int count = reader.ReadInt32();
            if (count < 0 || !hints.Unnamed.Add(count)) throw new ElfFormatException("Invalid argument hint unnamed call");
        }
        void Counted(SortedDictionary<string, SortedSet<int>> calls)
        {
            for (int i = Count(8); i > 0; i--)
            {
                string name = Text();
                SortedSet<int> counts = new();
                for (int c = Count(4); c > 0; c--)
                {
                    int count = reader.ReadInt32();
                    if (count < 0 || !counts.Add(count)) throw new ElfFormatException("Invalid argument hint unnamed call");
                }
                if (counts.Count == 0 || !calls.TryAdd(name, counts)) throw new ElfFormatException("Invalid argument hint unnamed call");
            }
        }
        Counted(hints.CellCalls);
        for (int i = Count(4); i > 0; i--)
            if (!hints.CellsWritten.Add(Text())) throw new ElfFormatException("Duplicate argument hint cell");
        for (int i = Count(8); i > 0; i--)
        {
            string cell = Text();
            SortedSet<string> parameters = new(StringComparer.Ordinal);
            for (int p = Count(4); p > 0; p--)
                if (!parameters.Add(Text())) throw new ElfFormatException("Duplicate argument hint cell parameter");
            if (parameters.Count == 0 || !hints.CellParams.TryAdd(cell, parameters)) throw new ElfFormatException("Invalid argument hint cell parameters");
        }
        Counted(hints.ParamCalls);
        for (int i = Count(8); i > 0; i--)
        {
            string type = Text();
            SortedSet<long> slots = new();
            for (int s = Count(8); s > 0; s--)
            {
                long slot = reader.ReadInt64();
                if (slot < 0 || !slots.Add(slot)) throw new ElfFormatException("Invalid argument hint type slot");
            }
            if (!hints.TypeSlots.TryAdd(type, slots)) throw new ElfFormatException("Duplicate argument hint type");
        }
        return hints;
    }
}

/// <summary>What an argument is on the machine: a word, eight bytes, or a four-byte float (the x86 backend's RegisterArgs.Shape has the same three).</summary>
public enum ArgumentKind : byte { Word, Wide, Float }

/// <summary>What a function does with a parameter that a known value would change most.</summary>
public enum ArgumentShape : byte
{
    /// <summary>Nothing told apart: read, stored, passed on.</summary>
    Plain,
    /// <summary>Compared with a constant or tested, a branch taken on the answer: known, a way of the function goes.</summary>
    Compared,
    /// <summary>Written again inside the function: what a caller passed is not what every read of it finds.</summary>
    Written,
}

/// <summary>One function's side: its parameters and its calls.</summary>
public sealed class ArgumentFunction
{
    public ArgumentFunction(int parameters)
    {
        Kinds = new ArgumentKind[parameters];
        Reads = new int[parameters];
        Folds = new int[parameters];
        Shapes = new ArgumentShape[parameters];
        Fields = new int[]?[parameters];
    }

    /// <summary>A struct of more words read than this is left an address.</summary>
    public const int MostFields = 3;

    /// <summary>
    /// Its parameters may not be changed whoever calls it: foreign code
    /// enters it (C's ways in, [StackArguments]), it pops its own
    /// arguments, it is an async method's or a state machine's, its body
    /// is another image's or one this image may not keep (Module.
    /// GoesElsewhere, LibraryPrivate: the calls reach that image's, as
    /// compiled), or the unit could not tell. One unit's copy saying so
    /// fixes every unit's (ArgumentSolver.Solve).
    /// </summary>
    public bool Fixed { get; set; }
    /// <summary>It calls itself, directly: a version of it would call the function, not the version.</summary>
    public bool Recursive { get; set; }
    /// <summary>
    /// Other units may define it too (a generic body compiled where it is
    /// used, merged at the link): what is taken from it is taken from every
    /// copy alike, but nothing new is made beside it under a name of its
    /// own -- each copy's unit would make one.
    /// </summary>
    public bool Copies { get; set; }
    /// <summary>Its instructions, as the unit had it when it said this.</summary>
    public int Size { get; set; }
    public ArgumentKind[] Kinds { get; }
    /// <summary>How many instructions read each parameter (0: none, the parameter is dead).</summary>
    public int[] Reads { get; }
    /// <summary>How many instructions the unit judges a known value of each would fold away.</summary>
    public int[] Folds { get; }
    public ArgumentShape[] Shapes { get; }
    /// <summary>
    /// Per parameter that is a struct's address the function does nothing
    /// with but read words through -- no store, no call given it, nothing
    /// kept of it, and not the object a method is called on -- the offsets
    /// it reads, ascending (at most MostFields); null for any other. Such a
    /// struct, where every caller passes it by value, can come as those
    /// words themselves.
    /// </summary>
    public int[]?[] Fields { get; }
    /// <summary>Every call it makes by name -- a function's label, or a virtual slot's name (VirtualTargets.Prefix).</summary>
    public List<ArgumentCall> Calls { get; } = new();
}

/// <summary>A call: whom, how deep in loops, how many times the function makes it just so, and what stands in each argument's place.</summary>
public readonly record struct ArgumentCall(string Callee, byte Depth, int Count, ArgumentValue[] Arguments)
{
    /// <summary>The arguments that are structs passed by value, a bit each by its place (Instr.PassedByValue, the call's own first argument 0).</summary>
    public ulong ByValue { get; init; }
}

public enum ArgumentValueKind : byte { Unknown, Constant, Address, Parameter }

/// <summary>
/// What a call passes in one place: a number, a symbol's address (and an
/// offset from it), the caller's own parameter of that index handed on
/// unchanged, or nothing the unit can name.
/// </summary>
public readonly record struct ArgumentValue(ArgumentValueKind Kind, long Number, string? Symbol)
{
    public static ArgumentValue Of(long constant) => new(ArgumentValueKind.Constant, constant, null);
    public static ArgumentValue At(string symbol, long offset) => new(ArgumentValueKind.Address, offset, symbol);
    public static ArgumentValue Passed(int parameter) => new(ArgumentValueKind.Parameter, parameter, null);
    public bool Known => Kind is ArgumentValueKind.Constant or ArgumentValueKind.Address;
}
