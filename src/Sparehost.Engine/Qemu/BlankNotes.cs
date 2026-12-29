namespace Sparehost.Engine.Qemu;

/// <summary>
/// The blank notes (settings and what to start) of QEMU's firmware for x64. They should come with QEMU as edk2-i386-vars.fd,
/// and QEMU 11.2 forgot them, so they are written here: byte for byte what edk2 makes for its 4 MB firmware
/// (OvmfPkg/Include/Fdf/VarStore.fdf.inc). An erased chip isn't enough: the firmware stops at it.
/// </summary>
static class BlankNotes
{
    const int Size = 0x84000, Work = 0x41000;
    /// <summary>The program and its notes fill 4 MB together; these notes fit no other program.</summary>
    public const int CodeSize = (4 << 20) - Size;

    public static byte[] ForX64()
    {
        var notes = new byte[Size];
        Array.Fill(notes, (byte)0xFF);
        ReadOnlySpan<byte> volume =
        [
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0x8D, 0x2B, 0xF1, 0xFF, 0x96, 0x76, 0x8B, 0x4C, 0xA9, 0x85, 0x27, 0x47, 0x07, 0x5B, 0x4F, 0x50,   // what it is: gEfiSystemNvDataFvGuid
            0x00, 0x40, 0x08, 0, 0, 0, 0, 0,                                                                  // its size
            0x5F, 0x46, 0x56, 0x48, 0xFF, 0xFE, 0x04, 0x00, 0x48, 0x00, 0xAF, 0xB8, 0x00, 0x00, 0x00, 0x02,   // "_FVH", attributes, header length, checksum, version
            0x84, 0, 0, 0, 0x00, 0x10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,                                          // 0x84 blocks of 4 KB
            0x78, 0x2C, 0xF3, 0xAA, 0x7B, 0x94, 0x9A, 0x43, 0xA1, 0x80, 0x2E, 0x14, 0x4E, 0xC3, 0x77, 0x92,   // the settings: gEfiAuthenticatedVariableGuid
            0xB8, 0xFF, 0x03, 0x00, 0x5A, 0xFE, 0, 0, 0, 0, 0, 0,                                             // their room, formatted, healthy
        ];
        ReadOnlySpan<byte> work =
        [
            0x2B, 0x29, 0x58, 0x9E, 0x68, 0x7C, 0x7D, 0x49, 0xA0, 0xCE, 0x65, 0x00, 0xFD, 0x9F, 0x1B, 0x95,   // gEdkiiWorkingBlockSignatureGuid
            0x2C, 0xAF, 0x2C, 0x64, 0xFE, 0xFF, 0xFF, 0xFF, 0xE0, 0x0F, 0, 0, 0, 0, 0, 0,                     // checksum, valid, room
        ];
        volume.CopyTo(notes);
        work.CopyTo(notes.AsSpan(Work));
        return notes;
    }
}
