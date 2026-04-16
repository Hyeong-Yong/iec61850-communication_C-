using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using SharpPcap;

namespace SvSubscriberSharpPcap {
    internal class Program {
        // ====== User settings ======
        private const string TargetInterfaceFriendlyName = "이더넷";
        private const ushort TargetAppId = 0x4000;

        // null 이면 svID 필터 안 함
        private const string? TargetSvId = null; // 예: "GENERATOR_SV"

        private static void Main(string[] args) {
            Console.WriteLine("=== SharpPcap IEC61850 SV Subscriber ===");

            var devices = CaptureDeviceList.Instance;

            if (devices.Count == 0) {
                Console.WriteLine("No capture devices found.");
                return;
            }

            Console.WriteLine("[Available interfaces]");
            for (int i = 0; i < devices.Count; i++) {
                var d = devices[i];
                Console.WriteLine($"{i}:");
                Console.WriteLine($"   Name        : {d.Name}");
                Console.WriteLine($"   Description : {d.Description}");

                try {
                    if (d is SharpPcap.LibPcap.LibPcapLiveDevice ld) {
                        Console.WriteLine($"   FriendlyName: {ld.Interface?.FriendlyName}");
                    }
                }
                catch {
                }
            }

            var device = FindDevice(devices, TargetInterfaceFriendlyName);
            if (device == null) {
                Console.WriteLine();
                Console.WriteLine($"Target interface not found: {TargetInterfaceFriendlyName}");
                Console.WriteLine("Change TargetInterfaceFriendlyName or choose by index.");
                return;
            }

            Console.WriteLine();
            Console.WriteLine($"Using device:");
            Console.WriteLine($"  Name        : {device.Name}");
            Console.WriteLine($"  Description : {device.Description}");

            device.OnPacketArrival += Device_OnPacketArrival;

            // Promiscuous 권장
            device.Open(DeviceModes.Promiscuous, read_timeout: 1000);

            // VLAN 유무 둘 다 받을 수 있게 ether proto 기반으로 필터
            // 일부 환경에서는 아래 필터 대신 전체 수신 후 코드에서 판별하는 것이 더 안전
            // device.Filter = "ether proto 0x88ba or vlan";

            Console.WriteLine();
            Console.WriteLine("Capture started. Press Ctrl+C to stop.");
            device.StartCapture();

            bool running = true;
            Console.CancelKeyPress += (s, e) => {
                e.Cancel = true;
                running = false;
            };

            while (running) {
                System.Threading.Thread.Sleep(200);
            }

            device.StopCapture();
            device.Close();
            Console.WriteLine("Stopped.");
        }

        private static ICaptureDevice? FindDevice(CaptureDeviceList devices, string targetFriendlyName) {
            foreach (var d in devices) {
                try {
                    if (d is SharpPcap.LibPcap.LibPcapLiveDevice ld) {
                        string? friendly = ld.Interface?.FriendlyName;
                        if (!string.IsNullOrWhiteSpace(friendly) &&
                            string.Equals(friendly, targetFriendlyName, StringComparison.OrdinalIgnoreCase)) {
                            return d;
                        }
                    }
                }
                catch {
                }
            }

            foreach (var d in devices) {
                if (!string.IsNullOrWhiteSpace(d.Description) &&
                    d.Description.IndexOf(targetFriendlyName, StringComparison.OrdinalIgnoreCase) >= 0) {
                    return d;
                }
            }

            return null;
        }

        private static void Device_OnPacketArrival(object sender, PacketCapture e) {
            try {
                var raw = e.GetPacket();
                var frame = raw.Data;

                if (frame == null || frame.Length < 14)
                    return;

                if (!TryParseSvFrame(frame, out ParsedSvFrame sv))
                    return;

                if (sv.AppId != TargetAppId)
                    return;

                if (TargetSvId != null &&
                    !string.Equals(sv.SvId, TargetSvId, StringComparison.Ordinal))
                    return;

                PrintSvFrame(sv);
            }
            catch (Exception ex) {
                Console.WriteLine($"[ERROR] {ex.Message}");
            }
        }

        private static bool TryParseSvFrame(byte[] frame, out ParsedSvFrame result) {
            result = default!;

            if (frame.Length < 14)
                return false;

            int offset = 0;

            byte[] dstMac = frame.Skip(offset).Take(6).ToArray();
            offset += 6;

            byte[] srcMac = frame.Skip(offset).Take(6).ToArray();
            offset += 6;

            ushort etherType = ReadUInt16BE(frame, offset);
            offset += 2;

            bool hasVlan = false;
            ushort vlanTci = 0;

            if (etherType == 0x8100) {
                hasVlan = true;

                if (frame.Length < offset + 4)
                    return false;

                vlanTci = ReadUInt16BE(frame, offset);
                offset += 2;

                etherType = ReadUInt16BE(frame, offset);
                offset += 2;
            }

            if (etherType != 0x88BA)
                return false;

            if (frame.Length < offset + 8)
                return false;

            ushort appId = ReadUInt16BE(frame, offset); offset += 2;
            ushort length = ReadUInt16BE(frame, offset); offset += 2;
            ushort reserved1 = ReadUInt16BE(frame, offset); offset += 2;
            ushort reserved2 = ReadUInt16BE(frame, offset); offset += 2;

            // SV header 이후 APDU 시작
            int apduStart = offset;

            if (frame.Length < apduStart + 2)
                return false;

            // Publisher가 savPdu = 0x60 로 넣음
            byte savPduTag = frame[offset++];
            if (savPduTag != 0x60)
                return false;

            int savPduLen = ReadBerLength(frame, ref offset);
            int savPduEnd = offset + savPduLen;

            if (savPduEnd > frame.Length)
                return false;

            int? noAsdu = null;
            string? svId = null;
            ushort? smpCnt = null;
            uint? confRev = null;
            byte? smpSynch = null;
            ushort? smpRate = null;
            byte[]? dataset = null;

            while (offset < savPduEnd) {
                byte tag = frame[offset++];
                int len = ReadBerLength(frame, ref offset);

                if (offset + len > savPduEnd)
                    return false;

                switch (tag) {
                    case 0x80: // noASDU
                        if (len == 1)
                            noAsdu = frame[offset];
                        break;

                    case 0xA2: // seqASDU
                        ParseSeqAsdu(
                            frame,
                            offset,
                            len,
                            ref svId,
                            ref smpCnt,
                            ref confRev,
                            ref smpSynch,
                            ref smpRate,
                            ref dataset);
                        break;
                }

                offset += len;
            }

            if (svId == null || smpCnt == null || confRev == null || dataset == null)
                return false;

            if (dataset.Length < 64)
                return false;

            int[] values = ParseDataSetValues(dataset);

            result = new ParsedSvFrame {
                DstMac = FormatMac(dstMac),
                SrcMac = FormatMac(srcMac),
                HasVlan = hasVlan,
                VlanPriority = hasVlan ? (byte)((vlanTci >> 13) & 0x07) : (byte)0,
                VlanId = hasVlan ? (ushort)(vlanTci & 0x0FFF) : (ushort)0,
                AppId = appId,
                Length = length,
                Reserved1 = reserved1,
                Reserved2 = reserved2,
                NoAsdu = noAsdu ?? 0,
                SvId = svId,
                SmpCnt = smpCnt.Value,
                ConfRev = confRev.Value,
                SmpSynch = smpSynch ?? 0,
                SmpRate = smpRate ?? 0,
                RawData = dataset,
                Ia = values[0],
                Ib = values[1],
                Ic = values[2],
                In = values[3],
                Ua = values[4],
                Ub = values[5],
                Uc = values[6],
                Un = values[7]
            };

            return true;
        }

        private static void ParseSeqAsdu(
            byte[] buffer,
            int seqOffset,
            int seqLength,
            ref string? svId,
            ref ushort? smpCnt,
            ref uint? confRev,
            ref byte? smpSynch,
            ref ushort? smpRate,
            ref byte[]? dataset) {
            int offset = seqOffset;
            int end = seqOffset + seqLength;

            while (offset < end) {
                byte tag = buffer[offset++];
                int len = ReadBerLength(buffer, ref offset);

                if (offset + len > end)
                    return;

                if (tag == 0x30) // ASDU
                {
                    ParseAsdu(
                        buffer,
                        offset,
                        len,
                        ref svId,
                        ref smpCnt,
                        ref confRev,
                        ref smpSynch,
                        ref smpRate,
                        ref dataset);
                }

                offset += len;
            }
        }

        private static void ParseAsdu(
            byte[] buffer,
            int asduOffset,
            int asduLength,
            ref string? svId,
            ref ushort? smpCnt,
            ref uint? confRev,
            ref byte? smpSynch,
            ref ushort? smpRate,
            ref byte[]? dataset) {
            int offset = asduOffset;
            int end = asduOffset + asduLength;

            while (offset < end) {
                byte tag = buffer[offset++];
                int len = ReadBerLength(buffer, ref offset);

                if (offset + len > end)
                    return;

                switch (tag) {
                    case 0x80: // svID
                        svId = System.Text.Encoding.ASCII.GetString(buffer, offset, len);
                        break;

                    case 0x82: // smpCnt
                        if (len == 2)
                            smpCnt = ReadUInt16BE(buffer, offset);
                        break;

                    case 0x83: // confRev
                        if (len == 4)
                            confRev = ReadUInt32BE(buffer, offset);
                        break;

                    case 0x85: // smpSynch
                        if (len == 1)
                            smpSynch = buffer[offset];
                        break;

                    case 0x86: // smpRate
                        if (len == 2)
                            smpRate = ReadUInt16BE(buffer, offset);
                        break;

                    case 0x87: // seqData
                        dataset = new byte[len];
                        Buffer.BlockCopy(buffer, offset, dataset, 0, len);
                        break;
                }

                offset += len;
            }
        }

        private static int[] ParseDataSetValues(byte[] dataset) {
            // Publisher 기준:
            // 8채널 × (INT32 value + 4 byte quality)
            // 총 64 byte
            //
            // 순서:
            // Ia, Ib, Ic, In, Ua, Ub, Uc, Un

            int[] values = new int[8];
            int offset = 0;

            for (int i = 0; i < 8; i++) {
                values[i] = ReadInt32BE(dataset, offset);
                offset += 4;

                // quality 4 bytes skip
                offset += 4;
            }

            return values;
        }

        private static ushort ReadUInt16BE(byte[] data, int offset) {
            return (ushort)((data[offset] << 8) | data[offset + 1]);
        }

        private static uint ReadUInt32BE(byte[] data, int offset) {
            return ((uint)data[offset] << 24) |
                   ((uint)data[offset + 1] << 16) |
                   ((uint)data[offset + 2] << 8) |
                   data[offset + 3];
        }

        private static int ReadInt32BE(byte[] data, int offset) {
            uint u = ((uint)data[offset] << 24) |
                     ((uint)data[offset + 1] << 16) |
                     ((uint)data[offset + 2] << 8) |
                     data[offset + 3];

            return unchecked((int)u);
        }

        private static int ReadBerLength(byte[] data, ref int offset) {
            if (offset >= data.Length)
                throw new FormatException("BER length parse failed.");

            byte b = data[offset++];

            // short form
            if ((b & 0x80) == 0)
                return b;

            int numBytes = b & 0x7F;
            if (numBytes == 0 || numBytes > 4)
                throw new FormatException("Unsupported BER long-form length.");

            int value = 0;
            for (int i = 0; i < numBytes; i++) {
                if (offset >= data.Length)
                    throw new FormatException("BER length parse overflow.");

                value = (value << 8) | data[offset++];
            }

            return value;
        }

        private static string FormatMac(byte[] mac) {
            return string.Join(":", mac.Select(b => b.ToString("X2")));
        }

        private static void PrintSvFrame(ParsedSvFrame sv) {
            Console.WriteLine("====================================================");
#if false
            Console.WriteLine($"Time     : {DateTime.Now:HH:mm:ss.fff}");
            Console.WriteLine($"Dst MAC  : {sv.DstMac}");
            Console.WriteLine($"Src MAC  : {sv.SrcMac}");
            Console.WriteLine($"VLAN     : {(sv.HasVlan ? $"Yes (PRI={sv.VlanPriority}, ID={sv.VlanId})" : "No")}");
            Console.WriteLine($"APPID    : 0x{sv.AppId:X4}");
            Console.WriteLine($"Length   : {sv.Length}");
            Console.WriteLine($"svID     : {sv.SvId}");
            Console.WriteLine($"smpCnt   : {sv.SmpCnt}");
            Console.WriteLine($"confRev  : {sv.ConfRev}");
            Console.WriteLine($"smpSynch : {sv.SmpSynch}");
            Console.WriteLine($"smpRate  : {sv.SmpRate}");
            Console.WriteLine();
#endif       
            Console.WriteLine($"Ia={sv.Ia,10}   Ib={sv.Ib,10}   Ic={sv.Ic,10}   In={sv.In,10}");
            Console.WriteLine($"Ua={sv.Ua,10}   Ub={sv.Ub,10}   Uc={sv.Uc,10}   Un={sv.Un,10}");
            Console.WriteLine("====================================================");
        }

        private sealed class ParsedSvFrame {
            public string DstMac { get; set; } = "";
            public string SrcMac { get; set; } = "";
            public bool HasVlan { get; set; }
            public byte VlanPriority { get; set; }
            public ushort VlanId { get; set; }
            public ushort AppId { get; set; }
            public ushort Length { get; set; }
            public ushort Reserved1 { get; set; }
            public ushort Reserved2 { get; set; }
            public int NoAsdu { get; set; }
            public string SvId { get; set; } = "";
            public ushort SmpCnt { get; set; }
            public uint ConfRev { get; set; }
            public byte SmpSynch { get; set; }
            public ushort SmpRate { get; set; }
            public byte[] RawData { get; set; } = Array.Empty<byte>();

            public int Ia { get; set; }
            public int Ib { get; set; }
            public int Ic { get; set; }
            public int In { get; set; }

            public int Ua { get; set; }
            public int Ub { get; set; }
            public int Uc { get; set; }
            public int Un { get; set; }
        }
    }
}