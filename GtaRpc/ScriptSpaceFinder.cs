namespace GtaRpc;

/// <summary>
/// Runtime locator for the LCS SCM globals, using the same code-pattern approach as
/// CheatDevice Remastered (src/cheats.c, LCS block):
///   CTheScripts::IsPlayerOnAMission loads a pointer variable whose *value* is the
///   byte offset of $ONMISSION inside ScriptSpace; another pointer variable holds
///   the ScriptSpace base itself. The flag is Read(ScriptSpace + offset). Locating
///   both at runtime makes this work across disc versions (v1.05/v3.00/…) where the
///   absolute SCM heap address in the autosplitter differs.
/// </summary>
public static class LcsScriptSpaceFinder
{
    private const uint ScanStart = 0x08800000;
    private const uint ScanLength = 0x00800000; // 8 MiB: executable + static data
    private const int ChunkSize = 256 * 1024;
    private const int Overlap = 64;

    /// <summary>
    /// Find (scriptSpacePointerAddress, onMissionFlagPointerAddress) — PSP addresses of the
    /// two pointer variables. Returns false if either pattern is not found.
    /// </summary>
    public static bool TryResolve(IMemoryReader mem, out uint scriptSpacePointerAddress, out uint onMissionFlagPointerAddress)
    {
        scriptSpacePointerAddress = 0;
        onMissionFlagPointerAddress = 0;

        uint? foundScript = null;
        uint? foundOnMission = null;

        uint pos = ScanStart;
        uint end = ScanStart + ScanLength;
        while (pos < end && (foundScript is null || foundOnMission is null))
        {
            int want = (int)Math.Min((uint)(ChunkSize + Overlap), end - pos);
            var chunk = mem.ReadBytes(pos, want);
            if (chunk is null) { pos += ChunkSize; continue; }

            // Word-aligned scan. Pattern anchors are at +0x28/+0x2C from the lui, and
            // the ScriptSpace trigger also inspects addr-0x34, hence the overlap.
            for (int off = 0; off + 0x30 <= chunk.Length; off += 4)
            {
                uint addr = pos + (uint)off;

                if (foundOnMission is null && off + 0x30 <= chunk.Length)
                {
                    // lui $a0, imm ; lw $a0, imm($a0)   (IsPlayerOnAMission entry)
                    uint w0 = WordAt(chunk, off);
                    uint w1 = WordAt(chunk, off + 4);
                    if ((w0 & 0xFFFF0000) == 0x3C040000 && (w1 & 0xFFFF0000) == 0x8C840000 &&
                        WordAt(chunk, off + 0x20) == 0x14860003 &&
                        WordAt(chunk, off + 0x2C) == 0x34020001)
                    {
                        uint candidate = DerivePointer(w0, w1);
                        if (IsPspRamAddress(candidate)) foundOnMission = candidate;
                    }
                }

                if (foundScript is null && off >= 0x34)
                {
                    // lui $s0, imm ; lw $a1, imm($s0)   (ScriptSpace init)
                    uint w0 = WordAt(chunk, off);
                    uint w1 = WordAt(chunk, off + 4);
                    if ((w0 & 0xFFFF0000) == 0x3C100000 && (w1 & 0xFFFF0000) == 0x8E050000 &&
                        WordAt(chunk, off - 0x34) == 0x26100008 &&
                        WordAt(chunk, off + 0x28) == 0x34040001)
                    {
                        uint candidate = DerivePointer(w0, w1);
                        if (IsPspRamAddress(candidate)) foundScript = candidate;
                    }
                }
            }

            pos += ChunkSize;
        }

        if (foundScript is { } s && foundOnMission is { } o)
        {
            scriptSpacePointerAddress = s;
            onMissionFlagPointerAddress = o;
            return true;
        }
        return false;
    }

    private static uint WordAt(byte[] buf, int off) => BitConverter.ToUInt32(buf, off);

    /// <summary>(lui_imm &lt;&lt; 16) + sign-extended lw imm16.</summary>
    private static uint DerivePointer(uint luiWord, uint lwWord)
    {
        uint hi = luiWord & 0xFFFF;
        int lo = unchecked((short)(lwWord & 0xFFFF));
        return unchecked((hi << 16) + (uint)lo);
    }

    private static bool IsPspRamAddress(uint v) => v >= 0x08000000 && v < 0x0A000000;
}
