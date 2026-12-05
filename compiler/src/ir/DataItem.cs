#nullable enable
using System.Text;

namespace Corsac.Lang.Ir;

/// <summary>
/// Bytes with a name: a string literal, a vtable and its descriptor, the
/// static block. The backend places it in a section by its flags.
/// </summary>
public sealed class DataItem
{
    public string Name { get; }
    public byte[] Bytes { get; set; }
    public int Align { get; init; } = 4;
    public bool ReadOnly { get; init; }
    /// <summary>Zero-filled and not stored in the file: .bss.</summary>
    public bool Zero { get; init; }
    public bool Exported { get; init; } = true;
    public bool Coalescible { get; init; }

    /// <summary>
    /// Writable, but never holding a reference: a static array of numbers
    /// (Lowering.StaticArrayData). It goes to a section of its own outside the
    /// statics the collector reads as roots (__data_start.._end): read there,
    /// a table of constants -- SHA-256's, a CRC's -- was a list of words that
    /// look like addresses on i386, where the heap is most of the address
    /// space, and each kept whatever object lay there and everything it
    /// reached. One compile process kept 466 MB through one such table.
    /// </summary>
    public bool NoReferences { get; init; }

    /// <summary>
    /// AN OBJECT A PROGRAM CAN REACH AND LOCK, with the header any object has
    /// -- a string literal (the compiler's other read-only objects, type
    /// names, enum tables, UTF-8 data and context tokens, are never handed
    /// out as objects, and stay read-only): the runtime may lock it, which
    /// writes its sync word (Monitor.Enter, Sys.SyncWord), so a read-only one
    /// is not placed in read-only pages but with the image's objects
    /// (Section.ObjectsName, ObjectData.Place). Its contents stay ReadOnly to
    /// everything that reads them. `lock ("literal")` faulted on both
    /// targets while literals lay in the read-only segment.
    /// ONE OBJECT A LITERAL AN IMAGE: equal literals in two images (the
    /// kernel and a module, a program and a library) are two objects, as the
    /// C# specification allows -- the same instance is promised only within
    /// one assembly, and Roslyn marks every assembly NoStringInterning.
    /// </summary>
    public bool HasHeader { get; init; }

    /// <summary>
    /// METADATA (DescriptorLayout): a read-only table no reader takes as an
    /// object -- a descriptor, a display, an interface list, a map, a type
    /// context, a name -- whose words are 32 bits on every target and whose
    /// relocations are relative references from its anchor (DataReloc.Field;
    /// AnchorOf: in a self-relative table, each word is its own anchor),
    /// so no loader writes it. Placed in a metadata section.
    /// </summary>
    public bool Metadata { get; init; }

    /// <summary>
    /// A TYPE'S DESCRIPTOR, a metadata item whose anchor is its head past its
    /// start (DescriptorLayout.HeadBytes): placed with the other descriptors,
    /// for the link's packer.
    /// </summary>
    public bool Descriptor { get; init; }

    /// <summary>Where a metadata item's anchor is, past its start: a descriptor's head, a table's 0.</summary>
    public int AnchorOffset => Descriptor ? Corsac.Lang.Ir.DescriptorLayout.HeadBytes : 0;

    /// <summary>
    /// A SELF-RELATIVE METADATA TABLE: each reference the distance from its
    /// own word, not from the table's start -- a type context's argument
    /// table (Lowering.TypeContext), of which a shared method copy is handed
    /// a run from the middle (its dictionary, Lowering.NeedDictionary) and
    /// reads it knowing nothing of where the table begins. Read by LoadRef
    /// with the entry's own offset as its anchor (Lowering.ReadEntry).
    /// </summary>
    public bool SelfRelative { get; init; }

    /// <summary>The anchor a reference at `offset` is measured from, past the item's start.</summary>
    public int AnchorOf(int offset) => SelfRelative ? offset : AnchorOffset;

    /// <summary>
    /// Whether the `size` bytes at `at` are the constant the item's bytes say,
    /// in a target of `word`-byte words: everything a read-only item holds, but
    /// a string object's sync word (its second header word, HasHeader), which
    /// a lock writes. Every reader that folds a load from read-only data asks
    /// it (ReadOnlyFold, Devirtualize, EscapeFields).
    /// </summary>
    public bool IsConstantAt(long at, int size, int word) => !(HasHeader && at < 2 * word && at + size > word);

    /// <summary>
    /// A volatile static's: written where the program's IR cannot see -- by
    /// native code, a device, another thread through its address, the
    /// backend's own counting (SpillCount) -- so never taken for the zero
    /// nothing here stores in it (UnwrittenStatics).
    /// </summary>
    public bool Volatile { get; init; }

    /// <summary>The class library's rather than the program's; see Function.FromLibrary.</summary>
    public bool FromLibrary { get; init; }

    /// <summary>Written in the system library's own sources; see Function.SystemCode.</summary>
    public bool SystemCode { get; init; }

    /// <summary>A descriptor of a type made in generic code: a lambda's closure there (TypeDecl.InGenericCode); see Function.GenericCode.</summary>
    public bool GenericCode { get; init; }

    /// <summary>The full path of the source file; see Function.SourcePath.</summary>
    public string? SourcePath { get; init; }

    /// <summary>
    /// Where a static field's word was declared, and its name as written
    /// (`Type.Field`), for the unused-code report (UsesNotes): null for data
    /// nobody declared -- descriptors, strings, tables the compiler makes.
    /// </summary>
    public string? SourceFile { get; init; }
    public int Line { get; init; }
    public string? Display { get; init; }

    /// <summary>
    /// A class descriptor's: the descriptors of the shared copies its class
    /// chain stands on (TypeDecl.Canon) -- `t_Box$0024__canon` for a
    /// Box&lt;string&gt; or a class derived from one. A field of a shared
    /// instantiation is keyed by its copy (Lowering.FieldKey), so these are
    /// owners of the fields its objects hold, and its owned-field map counts
    /// theirs (Escape.FieldOwners). Names only, not relocations: nothing at
    /// the link needs the copy's descriptor to exist. Null for none.
    /// </summary>
    public string[]? SharedCopies { get; init; }

    public List<DataReloc> Relocs { get; } = new();

    public DataItem(string name, byte[] bytes)
    {
        Name = name;
        Bytes = bytes;
    }
}
