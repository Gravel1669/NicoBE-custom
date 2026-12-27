using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace NicoBE;

internal sealed record PscRecordingMetadata(
    DateTimeOffset PlaybackZeroUtc,
    ushort ServiceId,
    ushort NetworkId);

internal static class PscReader
{
    // "Pssc\r\n\x9a\n"
    private static ReadOnlySpan<byte> Magic => new byte[] { 0x50, 0x73, 0x73, 0x63, 0x0D, 0x0A, 0x9A, 0x0A };

    public static bool TryReadSidecar(string mp4Path, out PscRecordingMetadata? metadata)
    {
        metadata = null;
        if (string.IsNullOrWhiteSpace(mp4Path))
            return false;

        string pscPath = Path.ChangeExtension(mp4Path, ".psc");
        if (!File.Exists(pscPath))
            return false;

        try
        {
            return TryParseFile(pscPath, out metadata);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryParseFile(string pscPath, out PscRecordingMetadata? metadata)
    {
        metadata = null;
        byte[] data = File.ReadAllBytes(pscPath);
        int offset = 0;

        ushort? serviceId = null;
        ushort? networkId = null;
        DateTimeOffset? firstTotUtc = null;
        DateTimeOffset? eitStartUtc = null;

        var prevDict = new List<(ushort Pid, byte[] Section)>();

        while (offset + 32 <= data.Length)
        {
            ReadOnlySpan<byte> header = data.AsSpan(offset, 32);
            if (!header[..8].SequenceEqual(Magic))
                break;

            // psisiarc チャンクヘッダはすべてリトルエンディアン
            ushort timeListLen = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(10, 2));
            ushort dictLen = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(12, 2));
            ushort dictWinLen = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(14, 2));
            uint dictDataSize = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(16, 4));
            uint codeListLen = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(24, 4));

            int pos = offset + 32;
            long timeListBytes = (long)timeListLen * 4;
            long dictBytes = (long)dictLen * 2;
            long alignBytes = (dictDataSize % 2 == 1) ? 1 : 0;
            long codeListBytes = (long)codeListLen * 2;

            long totalBody = timeListBytes + dictBytes + dictDataSize + alignBytes + codeListBytes;
            if (pos + totalBody > data.Length)
                break;

            // 1. 時刻リストをスキップ
            pos += (int)timeListBytes;

            // 2. 辞書リスト読み取り（リトルエンディアン）
            ushort[] dictEntries = new ushort[dictLen];
            int newSectionCount = 0;
            for (int i = 0; i < dictLen; i++)
            {
                dictEntries[i] = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos, 2));
                pos += 2;
                if (dictEntries[i] < 4096)
                    newSectionCount++;
            }

            // 3. 新規セクションの PID リスト読み取り（リトルエンディアン, PID | 0xE000）
            if (pos + newSectionCount * 2 > data.Length)
                break;

            ushort[] newPids = new ushort[newSectionCount];
            for (int i = 0; i < newSectionCount; i++)
            {
                ushort rawPid = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos, 2));
                newPids[i] = (ushort)(rawPid & 0x1FFF);
                pos += 2;
            }

            // 4. 新規セクション本体読み取り＆辞書再構築
            var currentDict = new List<(ushort Pid, byte[] Section)>(dictWinLen);
            var referencedPrevIndices = new HashSet<int>();
            int newIdx = 0;

            for (int i = 0; i < dictLen; i++)
            {
                ushort entry = dictEntries[i];
                if (entry < 4096)
                {
                    int secSize = entry + 1;
                    if (pos + secSize > data.Length)
                        return false;

                    byte[] sec = data.AsSpan(pos, secSize).ToArray();
                    pos += secSize;

                    ushort pid = newPids[newIdx++];
                    currentDict.Add((pid, sec));
                    ParseSection(pid, sec, ref serviceId, ref networkId, ref firstTotUtc, ref eitStartUtc);
                }
                else
                {
                    int prevIndex = entry - 4096;
                    if (prevIndex >= 0 && prevIndex < prevDict.Count)
                    {
                        referencedPrevIndices.Add(prevIndex);
                        currentDict.Add(prevDict[prevIndex]);
                    }
                }
            }

            for (int i = 0; i < prevDict.Count && currentDict.Count < dictWinLen; i++)
            {
                if (!referencedPrevIndices.Contains(i))
                    currentDict.Add(prevDict[i]);
            }
            prevDict = currentDict;

            pos += (int)(alignBytes + codeListBytes);
            offset = pos;

            if (serviceId.HasValue && networkId.HasValue && (firstTotUtc.HasValue || eitStartUtc.HasValue))
                break;
        }

        DateTimeOffset? startUtc = firstTotUtc ?? eitStartUtc;
        if (!serviceId.HasValue || !networkId.HasValue || !startUtc.HasValue)
            return false;

        metadata = new PscRecordingMetadata(startUtc.Value, serviceId.Value, networkId.Value);
        return true;
    }

    private static void ParseSection(
        ushort pid,
        ReadOnlySpan<byte> sec,
        ref ushort? serviceId,
        ref ushort? networkId,
        ref DateTimeOffset? firstTotUtc,
        ref DateTimeOffset? eitStartUtc)
    {
        if (sec.Length < 8)
            return;

        byte tableId = sec[0];

        // MPEG-2 / ARIB PSI/SI セクション本体はビッグエンディアン
        // PAT (PID 0x0000, table_id 0x00): 最初の放送サービス (program_number != 0)
        if (pid == 0x0000 && tableId == 0x00 && !serviceId.HasValue)
        {
            int sectionLen = ((sec[1] & 0x0F) << 8) | sec[2];
            int end = Math.Min(sec.Length - 4, 3 + sectionLen - 4);
            for (int i = 8; i + 4 <= end; i += 4)
            {
                ushort progNum = BinaryPrimitives.ReadUInt16BigEndian(sec.Slice(i, 2));
                if (progNum != 0)
                {
                    serviceId = progNum;
                    break;
                }
            }
        }
        // NIT (PID 0x0010, table_id 0x40): network_id
        else if (pid == 0x0010 && tableId == 0x40 && !networkId.HasValue)
        {
            networkId = BinaryPrimitives.ReadUInt16BigEndian(sec.Slice(3, 2));
        }
        // SDT actual (PID 0x0011, table_id 0x42): original_network_id
        else if (pid == 0x0011 && tableId == 0x42 && !networkId.HasValue && sec.Length >= 10)
        {
            networkId = BinaryPrimitives.ReadUInt16BigEndian(sec.Slice(8, 2));
        }
        // TDT / TOT (PID 0x0014, table_id 0x70 or 0x73): 先頭時刻 (JST -> UTC)
        else if (pid == 0x0014 && (tableId == 0x70 || tableId == 0x73) && !firstTotUtc.HasValue)
        {
            if (TryDecodeAribMjdBcd(sec.Slice(3, 5), out DateTimeOffset jst))
                firstTotUtc = jst.ToUniversalTime();
        }
        // EIT p/f actual (PID 0x0012, table_id 0x4E, section_number 0x00)
        else if (pid == 0x0012 && tableId == 0x4E && sec[6] == 0x00 && sec.Length >= 26)
        {
            ushort eitServiceId = BinaryPrimitives.ReadUInt16BigEndian(sec.Slice(3, 2));
            if (!networkId.HasValue)
                networkId = BinaryPrimitives.ReadUInt16BigEndian(sec.Slice(10, 2));

            if (!eitStartUtc.HasValue && (!serviceId.HasValue || eitServiceId == serviceId.Value))
            {
                if (TryDecodeAribMjdBcd(sec.Slice(16, 5), out DateTimeOffset jst))
                    eitStartUtc = jst.ToUniversalTime();
            }
        }
    }

    private static bool TryDecodeAribMjdBcd(ReadOnlySpan<byte> bytes, out DateTimeOffset jstTime)
    {
        jstTime = default;
        if (bytes.Length < 5)
            return false;

        int mjd = (bytes[0] << 8) | bytes[1];
        if (mjd == 0xFFFF || mjd == 0)
            return false;

        int hour = BcdToInt(bytes[2]);
        int min = BcdToInt(bytes[3]);
        int sec = BcdToInt(bytes[4]);
        if (hour > 23 || min > 59 || sec > 59)
            return false;

        int yPrime = (int)((mjd - 15078.2) / 365.25);
        int mPrime = (int)((mjd - 14956.1 - (int)(yPrime * 365.25)) / 30.6001);
        int day = mjd - 14956 - (int)(yPrime * 365.25) - (int)(mPrime * 30.6001);
        int k = (mPrime == 14 || mPrime == 15) ? 1 : 0;
        int year = 1900 + yPrime + k;
        int month = mPrime - 1 - k * 12;

        try
        {
            jstTime = new DateTimeOffset(year, month, day, hour, min, sec, TimeSpan.FromHours(9));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int BcdToInt(byte b) => ((b >> 4) * 10) + (b & 0x0F);
}
