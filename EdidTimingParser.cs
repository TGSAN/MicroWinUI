using System;
using System.Collections.Generic;
using System.Linq;

namespace MicroWinUI
{
    internal sealed class EdidTiming
    {
        public int HActive { get; set; }
        public int VActive { get; set; }
        public int HBlank { get; set; }
        public int VBlank { get; set; }
        public long PixelClockHz { get; set; }
        public bool IsInterlaced { get; set; }
        public string Source { get; set; }

        public double HFreqHz
        {
            get
            {
                int hTotal = HActive + HBlank;
                return hTotal > 0 ? (double)PixelClockHz / hTotal : 0.0;
            }
        }

        public double VFreqHz
        {
            get
            {
                int vTotal = VActive + VBlank;
                return vTotal > 0 ? HFreqHz / vTotal : 0.0;
            }
        }

        // HDMI Data Island 每个包占 32 个像素时钟；每行水平消隐期约有 42 个时钟用于控制/前导/保护带
        public int PacketsPerLine
        {
            get { return HBlank > 42 ? (HBlank - 42) / 32 : 0; }
        }

        public double AudioPacketsPerSec
        {
            get { return PacketsPerLine * HFreqHz; }
        }
    }

    internal sealed class EdidAudioVideoProfile
    {
        public List<EdidTiming> Timings { get; } = new List<EdidTiming>();

        // 从 CTA-861 Audio Data Block 推导出的最高音频发包需求（包/秒）
        // 若未找到 Audio Data Block，则默认按 HBR（192,000 包/秒）保守处理
        public double RequiredAudioPacketsPerSec { get; set; } = 192000.0;

        public bool HasAudioDataBlock { get; set; }

        // 预留 1.5 倍余量以容纳 ACR 时钟恢复包、InfoFrame 与时钟抖动
        public double SafeAudioPacketsPerSec
        {
            get { return RequiredAudioPacketsPerSec * 1.5; }
        }
    }

    internal static class EdidTimingParser
    {
        private static readonly byte[] EdidHeader = { 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00 };

        // 常见 CTA-861 逐行视频标识码（VIC）标准时序表
        // (HActive, VActive, HBlank, VBlank, PixelClockHz)
        private static readonly Dictionary<int, EdidTiming> CtaVicTimings = new Dictionary<int, EdidTiming>
        {
            { 1, CreateVic(1, 640, 480, 160, 45, 25175000) },
            { 2, CreateVic(2, 720, 480, 138, 45, 27000000) },
            { 3, CreateVic(3, 720, 480, 138, 45, 27000000) },
            { 4, CreateVic(4, 1280, 720, 370, 30, 74250000) },
            { 16, CreateVic(16, 1920, 1080, 280, 45, 148500000) },
            { 17, CreateVic(17, 720, 576, 144, 49, 27000000) },
            { 18, CreateVic(18, 720, 576, 144, 49, 27000000) },
            { 19, CreateVic(19, 1280, 720, 700, 30, 74250000) },
            { 31, CreateVic(31, 1920, 1080, 720, 45, 148500000) },
            { 32, CreateVic(32, 1920, 1080, 830, 45, 74250000) },
            { 33, CreateVic(33, 1920, 1080, 720, 45, 74250000) },
            { 34, CreateVic(34, 1920, 1080, 280, 45, 74250000) },
            { 60, CreateVic(60, 1280, 720, 2020, 30, 59400000) },
            { 61, CreateVic(61, 1280, 720, 2680, 30, 74250000) },
            { 62, CreateVic(62, 1280, 720, 2020, 30, 74250000) },
            { 63, CreateVic(63, 1920, 1080, 280, 45, 297000000) },
            { 64, CreateVic(64, 1920, 1080, 720, 45, 297000000) },
            { 93, CreateVic(93, 3840, 2160, 1660, 90, 297000000) },
            { 94, CreateVic(94, 3840, 2160, 1440, 90, 297000000) },
            { 95, CreateVic(95, 3840, 2160, 560, 90, 297000000) },
            { 96, CreateVic(96, 3840, 2160, 1440, 90, 594000000) },
            { 97, CreateVic(97, 3840, 2160, 560, 90, 594000000) },
            { 98, CreateVic(98, 4096, 2160, 1404, 90, 297000000) },
            { 99, CreateVic(99, 4096, 2160, 1184, 90, 297000000) },
            { 100, CreateVic(100, 4096, 2160, 304, 90, 297000000) },
            { 101, CreateVic(101, 4096, 2160, 1184, 90, 594000000) },
            { 102, CreateVic(102, 4096, 2160, 304, 90, 594000000) },
            { 103, CreateVic(103, 3840, 2160, 1660, 90, 297000000) },
            { 104, CreateVic(104, 3840, 2160, 1440, 90, 297000000) },
            { 105, CreateVic(105, 3840, 2160, 560, 90, 297000000) },
            { 106, CreateVic(106, 3840, 2160, 1440, 90, 594000000) },
            { 107, CreateVic(107, 3840, 2160, 560, 90, 594000000) },
            { 117, CreateVic(117, 3840, 2160, 1440, 90, 1188000000) },
            { 118, CreateVic(118, 3840, 2160, 560, 90, 1188000000) },
            { 218, CreateVic(218, 4096, 2160, 1184, 90, 1188000000) },
            { 219, CreateVic(219, 4096, 2160, 304, 90, 1188000000) }
        };

        private static EdidTiming CreateVic(int vic, int hActive, int vActive, int hBlank, int vBlank, long pixelClockHz)
        {
            return new EdidTiming
            {
                HActive = hActive,
                VActive = vActive,
                HBlank = hBlank,
                VBlank = vBlank,
                PixelClockHz = pixelClockHz,
                IsInterlaced = false,
                Source = "CTA-VIC " + vic
            };
        }

        public static EdidAudioVideoProfile Parse(byte[] edid)
        {
            var profile = new EdidAudioVideoProfile();
            if (edid == null || edid.Length < 128)
            {
                return profile;
            }

            for (int i = 0; i < EdidHeader.Length; i++)
            {
                if (edid[i] != EdidHeader[i])
                {
                    return profile;
                }
            }

            // 1. 解析 Base Block (Block 0) 中的 4 个 18 字节 DTD
            for (int offset = 54; offset <= 108; offset += 18)
            {
                var dtd = ParseDtd(edid, offset);
                if (dtd != null)
                {
                    profile.Timings.Add(dtd);
                }
            }

            double maxRequiredAudioPackets = 0.0;
            bool foundAudioDataBlock = false;

            // 2. 解析所有 CTA-861 扩展块（Tag = 0x02）
            for (int blockOffset = 128; blockOffset + 128 <= edid.Length; blockOffset += 128)
            {
                if (edid[blockOffset] != 0x02)
                {
                    continue;
                }

                int dtdStart = edid[blockOffset + 2];
                int dbcEnd = blockOffset + Math.Min(dtdStart > 0 ? dtdStart : 127, 127);

                // 解析 Data Block Collection
                int pos = blockOffset + 4;
                while (pos < dbcEnd)
                {
                    byte header = edid[pos];
                    int tag = (header & 0xE0) >> 5;
                    int len = header & 0x1F;
                    int dataStart = pos + 1;
                    int dataEnd = dataStart + len;
                    if (dataEnd > dbcEnd)
                    {
                        break;
                    }

                    if (tag == 1) // Audio Data Block
                    {
                        for (int s = dataStart; s + 3 <= dataEnd; s += 3)
                        {
                            foundAudioDataBlock = true;
                            byte sad0 = edid[s];
                            byte sad1 = edid[s + 1];
                            double req = EstimateRequiredAudioPackets(sad0, sad1);
                            if (req > maxRequiredAudioPackets)
                            {
                                maxRequiredAudioPackets = req;
                            }
                        }
                    }
                    else if (tag == 2) // Video Data Block
                    {
                        for (int v = dataStart; v < dataEnd; v++)
                        {
                            int svd = edid[v];
                            int vic = DecodeVic(svd);
                            if (CtaVicTimings.TryGetValue(vic, out var timing))
                            {
                                profile.Timings.Add(timing);
                            }
                        }
                    }

                    pos = dataEnd;
                }

                // 解析扩展块里的 DTD
                if (dtdStart >= 4 && dtdStart < 127)
                {
                    for (int offset = blockOffset + dtdStart; offset + 18 <= blockOffset + 127; offset += 18)
                    {
                        if (edid[offset] == 0 && edid[offset + 1] == 0)
                        {
                            break;
                        }
                        var dtd = ParseDtd(edid, offset);
                        if (dtd != null)
                        {
                            profile.Timings.Add(dtd);
                        }
                    }
                }
            }

            profile.HasAudioDataBlock = foundAudioDataBlock;
            if (foundAudioDataBlock && maxRequiredAudioPackets > 0.0)
            {
                profile.RequiredAudioPacketsPerSec = maxRequiredAudioPackets;
            }
            else
            {
                // 若 EDID 缺失或未包含 Audio Data Block，则按 HBR 标准 192k 包/秒兜底
                profile.RequiredAudioPacketsPerSec = 192000.0;
            }

            return profile;
        }

        public static EdidTiming FindBestMatchingTiming(
            EdidAudioVideoProfile profile,
            int width,
            int height,
            double vFreqHz,
            bool isInterlaced)
        {
            if (profile == null || profile.Timings.Count == 0 || width <= 0 || height <= 0 || vFreqHz <= 0)
            {
                return null;
            }

            return profile.Timings
                .Where(t => t.HActive == width
                    && t.VActive == height
                    && t.IsInterlaced == isInterlaced
                    && Math.Abs(t.VFreqHz - vFreqHz) <= 0.6)
                .OrderByDescending(t => t.AudioPacketsPerSec)
                .FirstOrDefault();
        }

        private static int DecodeVic(int svd)
        {
            // CTA-861 SVD 编码：1..64 与 129..192 的最高位表示 Native 标记
            if ((svd >= 1 && svd <= 64) || (svd >= 129 && svd <= 192))
            {
                return svd & 0x7F;
            }
            return svd;
        }

        private static double EstimateRequiredAudioPackets(byte sad0, byte sad1)
        {
            int formatCode = (sad0 >> 3) & 0x0F;
            int maxChannels = (sad0 & 0x07) + 1;
            double maxSampleRate = GetMaxSampleRateHz(sad1);

            switch (formatCode)
            {
                case 12: // Dolby TrueHD / Dolby MAT (Dolby Atmos for Home Theater)
                case 11: // DTS-HD
                case 10: // E-AC-3 (DD+ / JOC, 4x48kHz)
                    return 192000.0;

                case 1: // LPCM
                    if (maxChannels > 2)
                    {
                        return Math.Max(48000.0, maxSampleRate);
                    }
                    // 2 声道 LPCM 最多每包可装 4 个采样（高采样率时每采样仍需足够包率）
                    return Math.Max(48000.0, maxSampleRate / 4.0);

                default: // AC-3, DTS 等传统压缩格式
                    return Math.Max(48000.0, maxSampleRate);
            }
        }

        private static double GetMaxSampleRateHz(byte sad1)
        {
            int bits = sad1 & 0x7F;
            if ((bits & 0x40) != 0) return 192000.0;
            if ((bits & 0x20) != 0) return 176400.0;
            if ((bits & 0x10) != 0) return 96000.0;
            if ((bits & 0x08) != 0) return 88200.0;
            if ((bits & 0x04) != 0) return 48000.0;
            if ((bits & 0x02) != 0) return 44100.0;
            if ((bits & 0x01) != 0) return 32000.0;
            return 48000.0;
        }

        private static EdidTiming ParseDtd(byte[] edid, int offset)
        {
            if (offset + 18 > edid.Length)
            {
                return null;
            }

            int rawPixelClock = edid[offset] | (edid[offset + 1] << 8);
            if (rawPixelClock == 0)
            {
                return null; // Display Descriptor，不是 DTD 时序
            }

            int hActive = edid[offset + 2] | ((edid[offset + 4] & 0xF0) << 4);
            int hBlank = edid[offset + 3] | ((edid[offset + 4] & 0x0F) << 8);
            int vActive = edid[offset + 5] | ((edid[offset + 7] & 0xF0) << 4);
            int vBlank = edid[offset + 6] | ((edid[offset + 7] & 0x0F) << 8);
            bool isInterlaced = (edid[offset + 17] & 0x80) != 0;

            if (hActive <= 0 || vActive <= 0 || hBlank <= 0 || vBlank <= 0)
            {
                return null;
            }

            return new EdidTiming
            {
                HActive = hActive,
                VActive = vActive,
                HBlank = hBlank,
                VBlank = vBlank,
                PixelClockHz = rawPixelClock * 10000L,
                IsInterlaced = isInterlaced,
                Source = "DTD"
            };
        }
    }
}
