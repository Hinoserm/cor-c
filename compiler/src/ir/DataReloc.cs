#nullable enable
using System.Text;

namespace Corsac.Lang.Ir;

/// <summary>
/// A relocation inside a data item: the word at Offset holds the address of
/// Symbol plus Addend -- an absolute machine word (Field None: an object's
/// own type word, a reference an object holds) -- or, in a metadata item
/// (DataItem.Metadata), a 32-bit RELATIVE REFERENCE to it from the item's
/// anchor, of the field kind Field says (DescriptorLayout): whether it may be
/// another image's (Identity), is a function (Code), or is always this
/// image's own (Same). The backend writes the word pending (its distance past
/// the anchor and its kind) and the link its value.
/// </summary>
public readonly record struct DataReloc(int Offset, string Symbol, long Addend, DataField Field = DataField.None);

/// <summary>What a data item's relocated word is: an absolute machine word, or a metadata reference of a kind (DescriptorLayout.FieldKind).</summary>
public enum DataField : byte
{
    None = 0,
    Same = 1,
    Identity = 2,
    Code = 3,
}
