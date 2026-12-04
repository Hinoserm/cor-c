namespace Corsac.Lang.Ir;

/// <summary>One image's directories of object-local frame and stack-map tables.</summary>
public static class ManagedDirectory
{
    public const string Symbol = "__corsac_units";
    public const string FrameSymbol = "__corsac_frames";
    public const string StackMapSymbol = "__corsac_stackmaps";
    public const uint Magic = 0x52444d43; // CMDR
    /// <summary>
    /// Gc and Runtime check it beside the magic. 1: each record's table
    /// fields are the table's distance from the DIRECTORY'S START on both
    /// targets (DescriptorLayout's references; version 0 was the address on
    /// i386 and the distance from the field in long mode).
    /// </summary>
    public const uint Version = 1;
    public const int HeaderBytes = 16;
    public const int RecordBytes = 16; // frame distance/bytes, stack-map distance/bytes
    /// <summary>Its section: a metadata section, read-only in every image.</summary>
    public const string SectionName = DescriptorLayout.SectionPrefix + ".units";
}
