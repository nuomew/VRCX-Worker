using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using VRCX.Agent.Core;

namespace VRCX.SyncPlugin;

/// <summary>
/// Zero-dependency (zero ImageSharp) atomic PNG `iTXt` ("Description") metadata writer
/// producing 100% VRCX-compatible JSON metadata chunks for local VRChat screenshots.
/// </summary>
public static class LightweightPngMetadataWriter
{
    public const long MaxPngMetadataBytes = 25L * 1024L * 1024L;
    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    public static bool TryWriteVrcxMetadata(string? pngPath, LogTailCollector.LiveRoomSnapshot? room)
    {
        if (string.IsNullOrWhiteSpace(pngPath) || room == null || !File.Exists(pngPath))
        {
            return false;
        }
        if (!string.Equals(Path.GetExtension(pngPath), ".png", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            FileAttributes attrs = File.GetAttributes(pngPath);
            if ((attrs & FileAttributes.ReadOnly) != 0 || (attrs & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
            var fi = new FileInfo(pngPath);
            if (fi.Length < 24 || fi.Length > MaxPngMetadataBytes)
            {
                return false;
            }
            byte[] src = File.ReadAllBytes(pngPath);
            if (!TryLocateIendAndCheckExistingDescription(src, out int iendOffset, out bool alreadyHasDescription))
            {
                return false;
            }
            if (alreadyHasDescription)
            {
                return false;
            }

            string metadataJson = BuildVrcxMetadataJson(room);
            byte[] itxtChunk = BuildItxtChunk("Description", metadataJson);

            string tmpPath = $"{pngPath}.{Guid.NewGuid():N}.vrcxmeta.tmp";
            try
            {
                using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(src, 0, iendOffset);
                    fs.Write(itxtChunk, 0, itxtChunk.Length);
                    fs.Write(src, iendOffset, src.Length - iendOffset);
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tmpPath, pngPath, overwrite: true);
                return true;
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* ignore */ }
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    public static string BuildVrcxMetadataJson(LogTailCollector.LiveRoomSnapshot room)
    {
        var normalizedPlayers = new List<Dictionary<string, string>>(room.PlayersForMetadata.Count);
        foreach (Dictionary<string, string> entry in room.PlayersForMetadata)
        {
            entry.TryGetValue("id", out string? id);
            if (string.IsNullOrEmpty(id))
            {
                entry.TryGetValue("userId", out id);
            }
            entry.TryGetValue("displayName", out string? displayName);
            normalizedPlayers.Add(new Dictionary<string, string>
            {
                ["id"] = id ?? string.Empty,
                ["displayName"] = displayName ?? string.Empty
            });
        }

        return JsonConvert.SerializeObject(new
        {
            application = "VRCX",
            version = 2,
            world = new
            {
                id = room.CurrentWorldId,
                name = room.CurrentWorldName,
                instanceId = room.CurrentLocation
            },
            players = normalizedPlayers
        });
    }

    /// <summary>
    /// Reads a PNG `iTXt` chunk by keyword using pure binary scanning (zero external image library).
    /// </summary>
    public static string? TryReadItxtDescription(byte[] pngBytes, string keyword = "Description")
    {
        if (pngBytes.Length < 8 || !pngBytes.AsSpan(0, 8).SequenceEqual(PngSignature))
        {
            return null;
        }

        int pos = 8;
        while (pos + 12 <= pngBytes.Length)
        {
            int length = (int)BinaryPrimitives.ReadUInt32BigEndian(pngBytes.AsSpan(pos, 4));
            if (length < 0 || pos + 12L + length > pngBytes.Length)
            {
                return null;
            }
            string type = Encoding.ASCII.GetString(pngBytes, pos + 4, 4);
            if (type == "iTXt")
            {
                ReadOnlySpan<byte> data = pngBytes.AsSpan(pos + 8, length);
                int nul = data.IndexOf((byte)0);
                if (nul > 0)
                {
                    string foundKey = Encoding.ASCII.GetString(data.Slice(0, nul));
                    if (string.Equals(foundKey, keyword, StringComparison.Ordinal))
                    {
                        // Format: keyword \0 compFlag(1) compMethod(1) langTag \0 translatedKey \0 text
                        int idx = nul + 3;
                        if (idx <= data.Length)
                        {
                            int langEnd = data.Slice(idx).IndexOf((byte)0);
                            if (langEnd >= 0)
                            {
                                idx += langEnd + 1;
                                int transEnd = data.Slice(idx).IndexOf((byte)0);
                                if (transEnd >= 0)
                                {
                                    idx += transEnd + 1;
                                    return Encoding.UTF8.GetString(data.Slice(idx));
                                }
                            }
                        }
                    }
                }
            }
            else if (type == "IEND")
            {
                break;
            }
            pos += 12 + length;
        }
        return null;
    }

    private static bool TryLocateIendAndCheckExistingDescription(byte[] pngBytes, out int iendOffset, out bool alreadyHasDescription)
    {
        iendOffset = -1;
        alreadyHasDescription = false;
        if (pngBytes.Length < 8 || !pngBytes.AsSpan(0, 8).SequenceEqual(PngSignature))
        {
            return false;
        }

        int pos = 8;
        while (pos + 12 <= pngBytes.Length)
        {
            uint lenU32 = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.AsSpan(pos, 4));
            if (lenU32 > int.MaxValue || pos + 12L + lenU32 > pngBytes.Length)
            {
                return false;
            }
            int length = (int)lenU32;
            string type = Encoding.ASCII.GetString(pngBytes, pos + 4, 4);
            if (type == "iTXt")
            {
                ReadOnlySpan<byte> data = pngBytes.AsSpan(pos + 8, length);
                int nul = data.IndexOf((byte)0);
                if (nul > 0 && Encoding.ASCII.GetString(data.Slice(0, nul)) == "Description")
                {
                    alreadyHasDescription = true;
                }
            }
            else if (type == "IEND")
            {
                iendOffset = pos;
                return true;
            }
            pos += 12 + length;
        }
        return false;
    }

    private static byte[] BuildItxtChunk(string keyword, string utf8Text)
    {
        byte[] keyBytes = Encoding.ASCII.GetBytes(keyword);
        byte[] textBytes = Encoding.UTF8.GetBytes(utf8Text);
        // keyword + \0 + compFlag(0) + compMethod(0) + langTag(\0) + translatedKey(\0) + text
        byte[] data = new byte[keyBytes.Length + 5 + textBytes.Length];
        Buffer.BlockCopy(keyBytes, 0, data, 0, keyBytes.Length);
        Buffer.BlockCopy(textBytes, 0, data, keyBytes.Length + 5, textBytes.Length);

        byte[] chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(0, 4), (uint)data.Length);
        chunk[4] = (byte)'i';
        chunk[5] = (byte)'T';
        chunk[6] = (byte)'X';
        chunk[7] = (byte)'t';
        Buffer.BlockCopy(data, 0, chunk, 8, data.Length);
        uint crc = ComputeCrc32(chunk.AsSpan(4, 4 + data.Length));
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length, 4), crc);
        return chunk;
    }

    private static uint[] BuildCrc32Table()
    {
        uint[] table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            table[n] = c;
        }
        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < bytes.Length; i++)
        {
            crc = Crc32Table[(crc ^ bytes[i]) & 0xFF] ^ (crc >> 8);
        }
        return crc ^ 0xFFFFFFFFu;
    }
}
