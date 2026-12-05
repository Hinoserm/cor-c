#nullable enable
using Corsac.Lang.Ir;

namespace Corsac.Lang.Lower;

using Block = Corsac.Lang.Ir.Block;

/// <summary>
/// THE METADATA'S WORDS AS LOWERING WRITES AND READS THEM (DescriptorLayout).
/// Every word of a descriptor and of the tables it names is 32 bits on both
/// targets; every pointer among them is a relative reference from its
/// record's anchor (a descriptor's: its start plus its head, where its vtable
/// starts and what an object's word 0 holds; any other table's: its start,
/// except a type context's argument table, each of whose entries is its own
/// anchor -- ArgumentTable, ReadEntry),
/// written as a DataReloc of a field kind (DataField) and read by LoadRef.
/// One place for the offsets, so no builder or reader computes
/// `k * w - DescriptorBytes` again. Design: ~/projects/corc-relative-references-design.md.
/// </summary>
public sealed partial class Lowering
{
    /// <summary>
    /// THE VTABLE SLOTS ARE ABSOLUTE MACHINE WORDS (--absolute-slots), not
    /// relative references: the old encoding, for a world of images built for
    /// in-order machines, where the add a relative slot costs is two clocks a
    /// dispatch (the design's 5.3). Recorded in the objects' contract
    /// (TargetContract.AbsoluteSlots), which a link refuses to mix.
    /// </summary>
    public static bool AbsoluteSlots { get; set; }

    /// <summary>Where header word `word` is, past a descriptor's start.</summary>
    private static int Head(int word) => DescriptorLayout.HeaderWordOffset(word);

    /// <summary>Where header word `word` is, from a descriptor's anchor.</summary>
    private static int AtAnchor(int word) => DescriptorLayout.HeaderWordAt(word);

    /// <summary>A slot's bytes: 4 (relative), or the machine word (--absolute-slots).</summary>
    private int SlotBytes => DescriptorLayout.SlotBytes(AbsoluteSlots, _t.WordSize);

    /// <summary>Where slot `slot` is, past a descriptor's start.</summary>
    private int SlotOffset(int slot) => _t.DescriptorBytes + slot * SlotBytes;

    /// <summary>Where slot `slot` is, from a descriptor's anchor.</summary>
    private long SlotFromAnchor(long slot) => slot * SlotBytes;

    /// <summary>A 32-bit metadata word, little-endian.</summary>
    private static void Put32(byte[] into, int at, long value)
    {
        for (int i = 0; i < 4; i++) into[at + i] = (byte)(value >> (8 * i));
    }

    /// <summary>A slot's relocation: a code field, or an absolute word (--absolute-slots).</summary>
    private DataReloc SlotReloc(int at, string target) => AbsoluteSlots ? new DataReloc(at, target, 0) : new DataReloc(at, target, 0, DataField.Code);

    /// <summary>
    /// Whether an identity field read here may be indirect: any compile that is
    /// not the whole program may read another image's descriptors.
    /// </summary>
    private static bool MayBeIndirect => !ClosedWorld;

    private static DescriptorLayout.FieldKind KindOf(DataField field) => field switch
    {
        DataField.Identity => DescriptorLayout.FieldKind.Identity,
        DataField.Code => DescriptorLayout.FieldKind.Code,
        _ => DescriptorLayout.FieldKind.Same,
    };

    /// <summary>
    /// The reference at `offset` from the anchor `anchor` holds (a type's
    /// anchor: an object's word 0, or a table's start -- never an argument
    /// table's entry, ReadEntry's), decoded.
    /// </summary>
    private VReg ReadRef(Builder e, Operand anchor, long offset, DataField field, bool nullable)
        => e.LoadRef(anchor, offset, 0, KindOf(field), nullable, field == DataField.Identity && MayBeIndirect);

    private VReg ReadRef(Builder e, VReg anchor, long offset, DataField field, bool nullable)
        => ReadRef(e, RegOperand.Of(anchor), offset, field, nullable);

    /// <summary>The reference at `offset` past a descriptor's START (a Type's value: `desc`) holds, decoded from its anchor.</summary>
    private VReg ReadRefFromStart(Builder e, VReg start, long offset, DataField field, bool nullable)
        => e.LoadRef(RegOperand.Of(start), offset, _t.DescriptorBytes, KindOf(field), nullable, field == DataField.Identity && MayBeIndirect);

    /// <summary>The reference header word `word` of the descriptor that starts at `start` holds.</summary>
    private VReg ReadHeadRefFromStart(Builder e, VReg start, int word, DataField field, bool nullable = true)
        => ReadRefFromStart(e, start, Head(word), field, nullable);

    /// <summary>The reference header word `word` of the descriptor whose anchor is `vt` holds.</summary>
    private VReg ReadHeadRef(Builder e, VReg vt, int word, DataField field, bool nullable = true)
        => ReadRef(e, vt, AtAnchor(word), field, nullable);

    /// <summary>The 32-bit integer header word `word` of the descriptor whose anchor is `vt` holds, as a 32-bit value: read-only metadata, an immutable load.</summary>
    private VReg ReadHeadInt(Builder e, VReg vt, int word) => e.Load(IrType.I32, vt, AtAnchor(word), 4, immutable: true);

    /// <summary>The same, widened to the machine's word (sign-extended).</summary>
    private VReg ReadHeadWord(Builder e, VReg vt, int word)
    {
        VReg v = ReadHeadInt(e, vt, word);
        return _t.WordSize == 8 ? e.Unary(Opcode.SExt32, RegOperand.Of(v), IrType.I64) : v;
    }

    /// <summary>
    /// The reference a 32-bit word `raw` read from a table holds, decoded from
    /// the table's anchor `anchor` (DescriptorLayout): the anchor plus the word,
    /// or, `tagged` (an identity field an open-world compile reads) and bit 0
    /// set, the word in the slot that names. For a word read at an index only
    /// run time knows, where LoadRef's constant offset cannot say it.
    /// </summary>
    private VReg DecodeRef(VReg anchor, VReg raw, bool tagged)
    {
        VReg wide = _t.WordSize == 8 ? _e.Unary(Opcode.SExt32, RegOperand.Of(raw), IrType.I64) : raw;
        VReg direct = _e.Binary(Opcode.Add, RegOperand.Of(anchor), RegOperand.Of(wide), IrTypes.Word);
        if (!tagged) return direct;
        VReg result = _f.NewReg(IrTypes.Word, "metaref");
        Block indirect = _f.NewBlock("metaslot"), done = _f.NewBlock("metadone");
        _e.CopyTo(result, RegOperand.Of(direct));
        _e.Branch(_e.Binary(Opcode.And, raw, 1), indirect, done);
        _e.SetBlock(indirect);
        _e.CopyTo(result, RegOperand.Of(_e.Load(IrTypes.Word, direct, -1)));
        _e.Jump(done);
        _e.SetBlock(done);
        return result;
    }

    /// <summary>A table's leading count (an int32, DescriptorLayout), as the machine's word: read-only metadata, an immutable load.</summary>
    private VReg ReadTableCount(Builder e, VReg table)
    {
        VReg v = e.Load(IrType.I32, table, 0, 4, immutable: true);
        return _t.WordSize == 8 ? e.Unary(Opcode.SExt32, RegOperand.Of(v), IrType.I64) : v;
    }

    /// <summary>A descriptor's bytes: its head and `slots` slots (at least one, so its anchor is inside its symbol), the mark written.</summary>
    private byte[] DescriptorBlock(int slots)
    {
        byte[] block = new byte[_t.DescriptorBytes + Math.Max(1, slots) * SlotBytes];
        Put32(block, Head(DescriptorLayout.Mark), DescriptorLayout.MarkValue);
        return block;
    }

    /// <summary>A metadata table item (anchor its start), 4-aligned.</summary>
    private static DataItem TableItem(string sym, byte[] block) => new(sym, block) { ReadOnly = true, Metadata = true, Align = 4, Exported = false };

    /// <summary>
    /// A TYPE CONTEXT'S ARGUMENT TABLE (TypeContext, "ta_"): a count and its
    /// identity entries, each measured from its own word (DataItem.SelfRelative),
    /// so the run of it a call hands a shared method copy as its dictionary
    /// (NeedDictionary) reads alike wherever in the table it starts.
    /// </summary>
    private static DataItem ArgumentTable(string sym, byte[] block)
        => new(sym, block) { ReadOnly = true, Metadata = true, Align = 4, Exported = false, SelfRelative = true };

    /// <summary>The identity entry `offset` bytes past `table` of an argument table (ArgumentTable), or past a run of one: decoded from its own word.</summary>
    private VReg ReadEntry(Builder e, Operand table, long offset)
        => e.LoadRef(table, offset, checked((int)offset), KindOf(DataField.Identity), nullable: true, MayBeIndirect);

    private VReg ReadEntry(Builder e, VReg table, long offset) => ReadEntry(e, RegOperand.Of(table), offset);

    /// <summary>An integer header word.</summary>
    private static void HeadInt(byte[] block, int word, long value) => Put32(block, Head(word), value);

    /// <summary>A reference header word.</summary>
    private static void HeadRef(DataItem item, int word, string target, DataField field = DataField.Same, long addend = 0)
        => item.Relocs.Add(new DataReloc(Head(word), target, addend, field));

    /// <summary>
    /// A CLASS'S DISPLAY: the descriptors of its chain, root first and its
    /// own last (DescriptorLayout): the first eight inline, before its header,
    /// and any more in a deep display (`dd_` and the key) word 3 names, a
    /// count and the entries from depth 8 on. Every entry an identity field.
    /// </summary>
    private void WriteDisplay(DataItem item, IReadOnlyList<string> chain, string key)
    {
        int inline = Math.Min(chain.Count, DescriptorLayout.InlineDisplay);
        for (int d = 0; d < inline; d++)
            item.Relocs.Add(new DataReloc(DescriptorLayout.DisplayEntryOffset(d), chain[d], 0, DataField.Identity));
        if (chain.Count <= DescriptorLayout.InlineDisplay) return;
        int deep = chain.Count - DescriptorLayout.InlineDisplay;
        byte[] bytes = new byte[DescriptorLayout.DeepEntriesAt + deep * DescriptorLayout.WordBytes];
        Put32(bytes, DescriptorLayout.DeepCountAt, deep);
        DataItem table = TableItem("dd_" + key, bytes);
        for (int d = 0; d < deep; d++)
            table.Relocs.Add(new DataReloc(DescriptorLayout.DeepEntriesAt + d * DescriptorLayout.WordBytes, chain[DescriptorLayout.InlineDisplay + d], 0, DataField.Identity));
        _m.Data.Add(table);
        HeadRef(item, DescriptorLayout.DeepDisplay, table.Name);
    }

    /// <summary>
    /// AN INTERFACE LIST: a count and the interfaces' descriptors, each an
    /// identity field, named by header word 4 -- or nothing, for none.
    /// </summary>
    private void WriteInterfaces(DataItem item, string name, IReadOnlyList<string> faces)
    {
        if (faces.Count == 0) return;
        byte[] bytes = new byte[DescriptorLayout.WordBytes + faces.Count * DescriptorLayout.WordBytes];
        Put32(bytes, 0, faces.Count);
        DataItem list = TableItem(name, bytes);
        for (int i = 0; i < faces.Count; i++)
            list.Relocs.Add(new DataReloc(DescriptorLayout.WordBytes + i * DescriptorLayout.WordBytes, faces[i], 0, DataField.Identity));
        _m.Data.Add(list);
        HeadRef(item, DescriptorLayout.Interfaces, list.Name);
    }

    /// <summary>
    /// THE FUNCTION IN SLOT `slot` of the vtable `vt` (an object's word 0, the
    /// anchor): a relative reference decoded (a code field, never null), or
    /// with --absolute-slots the word itself.
    /// </summary>
    private VReg ReadSlot(Builder e, VReg vt, long slot)
        => AbsoluteSlots ? e.Load(IrTypes.Word, vt, slot * _t.WordSize)
            : e.LoadRef(RegOperand.Of(vt), slot * DescriptorLayout.WordBytes, 0, DescriptorLayout.FieldKind.Code, nullable: false, tagged: false);
}
