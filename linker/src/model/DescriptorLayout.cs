#nullable enable

namespace Corsac.Lang.Ir;

/// <summary>
/// THE METADATA'S LAYOUT, ONE FOR BOTH TARGETS. Every word of a type's
/// descriptor and of the tables it names is 32 bits on i386 and on x86-64
/// alike, and every pointer among them is a RELATIVE REFERENCE: the signed
/// distance from the record's ANCHOR to its target, so no read-only table
/// needs a loader's write in an image that moves (a position-independent
/// program, a shared object, a Windows image), and the tables lie in .rodata
/// in every image.
///
/// A DESCRIPTOR'S symbol is at its start, as every other symbol is at its
/// object's start (the coalescer, the cutter and the packer take a symbol's
/// range as its object), and its identity is that start: what displays,
/// interface lists and `typeof` compare. Its ANCHOR is HeadBytes past it,
/// where the vtable starts and what an object's word 0 holds: before it, the
/// inline display (InlineDisplay entries, the class itself among them) and
/// the twelve header words; after it, the slots.
///
/// A REFERENCE is 0 (null, in the fields whose format allows it), target -
/// anchor (direct, always even: every target is at least 2-aligned), or
/// slot - anchor + 1 (indirect: an identity field naming another image's
/// record through the loader's slot for it). Which fields may be indirect or
/// null is the field's, fixed by the table's format (FieldKind), so a reader
/// knows by the field alone what to test.
///
/// IN AN OBJECT AND UNTIL THE LINK WRITES IT, a reference is a MetaRef
/// relocation whose addend means what an addend always does, and whose WORD
/// holds its distance past its anchor with its field's kind in the low two
/// bits (Pending): the link writes S + A + distance - P.
///
/// Read by the compiler (lowering, the optimizers), the linker (the packer,
/// the link-time analyses) and, through constants of its own (gc.cor's Meta)
/// checked equal to these where the runtime is compiled
/// (Lowering.CheckMetaLayout), the runtime. Design: ~/projects/corc-relative-references-design.md.
/// </summary>
public static class DescriptorLayout
{
    /// <summary>The bytes of every metadata word, both targets.</summary>
    public const int WordBytes = 4;

    /// <summary>The display entries held inline, before the header: HotSpot's eight.</summary>
    public const int InlineDisplay = 8;

    /// <summary>The header's words.</summary>
    public const int HeaderWords = 12;

    /// <summary>The bytes before the anchor: the inline display and the header. Target.DescriptorBytes.</summary>
    public const int HeadBytes = (InlineDisplay + HeaderWords) * WordBytes;

    /// <summary>Where the header starts, past the descriptor's start.</summary>
    public const int HeaderStart = InlineDisplay * WordBytes;

    // The header's words, numbered as they have always been.
    public const int Name = 0, Size = 1, Depth = 2, DeepDisplay = 3, Interfaces = 4, Mark = 5, Flags = 6,
        Payload = 7, RefMap = 8, GcFlags = 9, Element = 10, OwnedMap = 11;

    /// <summary>An interface's word 8: its identity (shape) record.</summary>
    public const int Shape = 8;

    /// <summary>A class's word 10: its type-context table.</summary>
    public const int TypeContext = 10;

    /// <summary>An interface's word 11: its variance record.</summary>
    public const int Variance = 11;

    /// <summary>
    /// WORD 5, THE MARK: a constant every descriptor holds, by which the
    /// collector, the census and the optimizers tell a descriptor from any
    /// other memory -- with no relocation, as a word holding the
    /// descriptor's own address would need in every image that moves. "CDS1" read
    /// little-endian: odd, so never a direct reference, no small integer, and
    /// its version: a change of this layout makes it "CDS2".
    /// </summary>
    public const uint MarkValue = 0x31534443;

    /// <summary>Where header word `word` is, past the descriptor's start.</summary>
    public static int HeaderWordOffset(int word) => HeaderStart + word * WordBytes;

    /// <summary>Where header word `word` is, from the anchor: negative.</summary>
    public static int HeaderWordAt(int word) => HeaderWordOffset(word) - HeadBytes;

    /// <summary>Where inline display entry `depth` (below InlineDisplay) is, past the descriptor's start.</summary>
    public static int DisplayEntryOffset(int depth) => depth * WordBytes;

    /// <summary>Where inline display entry `depth` is, from the anchor.</summary>
    public static int DisplayEntryAt(int depth) => DisplayEntryOffset(depth) - HeadBytes;

    /// <summary>A deep display: its count, then the entries from InlineDisplay on.</summary>
    public const int DeepCountAt = 0, DeepEntriesAt = WordBytes;

    /// <summary>
    /// THE BYTES OF A SLOT: a relative reference, 4, by default; with
    /// --absolute-slots, a machine word holding the function's address (4 on
    /// i386, 8 on x86-64). One choice for a whole world of images that read
    /// one another's slots (the .corsac.abi contract's flag), never mixed.
    /// </summary>
    public static int SlotBytes(bool absoluteSlots, int machineWord) => absoluteSlots ? machineWord : WordBytes;

    /// <summary>Where slot `slot` is, from the anchor.</summary>
    public static int SlotAt(int slot, bool absoluteSlots, int machineWord) => slot * SlotBytes(absoluteSlots, machineWord);

    /// <summary>The fewest bytes a descriptor has: its head and one word past its anchor.</summary>
    public const int LeastBytes = HeadBytes + WordBytes;

    /// <summary>A METADATA FIELD'S KIND, in the low two bits of its pending word (Pending).</summary>
    public enum FieldKind
    {
        /// <summary>Its target is made by the image that makes the table: always direct.</summary>
        Same = 0,
        /// <summary>A type's identity, which may be another image's: indirect through the loader's slot when imported.</summary>
        Identity = 1,
        /// <summary>A function: direct, through the image's own stub for it when imported; never indirect.</summary>
        Code = 2,
    }

    /// <summary>
    /// A METADATA WORD AS IT LIES UNTIL THE LINK: its distance past its
    /// anchor, a multiple of 4, with its field's kind in the low two bits.
    /// </summary>
    public static int Pending(long distancePastAnchor, FieldKind kind)
    {
        if ((distancePastAnchor & 3) != 0 || distancePastAnchor < int.MinValue || distancePastAnchor > int.MaxValue)
            throw new InvalidOperationException($"a metadata word {distancePastAnchor} bytes past its anchor, not on a word");
        return (int)distancePastAnchor | (int)kind;
    }

    /// <summary>The field's kind a pending word holds.</summary>
    public static FieldKind KindOf(int pending)
    {
        int kind = pending & 3;
        if (kind == 3) throw new InvalidOperationException("a metadata word of no field kind (3)");
        return (FieldKind)kind;
    }

    /// <summary>The distance past its anchor a pending word holds.</summary>
    public static int DistanceOf(int pending) => pending & ~3;

    /// <summary>
    /// THE METADATA SECTIONS: where a PC-relative relocation is a metadata
    /// reference (RelocKind.MetaRef) and its word is pending (Pending).
    /// Descriptors in their own, for the packer. ELF32 objects carry their
    /// relocations as RELA, so the word keeps its distance and the entry its
    /// addend.
    /// </summary>
    public const string SectionPrefix = ".rodata.corsac.meta";
    public const string TypesSection = ".rodata.corsac.meta.types";
    public const string TablesSection = ".rodata.corsac.meta";
    /// <summary>The stack maps' and the frame tables' sections, metadata sections of their own (StackMapTable, FrameTableFormat).</summary>
    public const string StackMapsSection = ".rodata.corsac.meta.stackmaps";
    public const string FramesSection = ".rodata.corsac.meta.frames";

    /// <summary>Whether a section is a metadata section.</summary>
    public static bool IsMetadataSection(string name)
        => name.StartsWith(SectionPrefix, StringComparison.Ordinal)
        && (name.Length == SectionPrefix.Length || name[SectionPrefix.Length] == '.');
}
