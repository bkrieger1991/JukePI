using System.Buffers.Binary;
using System.Text;
using JukePI.Pi.Core;
using JukePI.Shared.Dtos;
using Xunit;

namespace JukePI.Pi.Test;

public sealed class UsbRfidTests
{
    private sealed class OneShotFakeReader : IRfidReader
    {
        private string? _pendingUid;

        public string ReaderName => "FakeOneShot";
        public bool SupportsRemovalDetection => false;

        public void PushTag(string uid) => _pendingUid = uid;

        public string? ReadUidNoBlock()
        {
            var uid = _pendingUid;
            _pendingUid = null;
            return uid;
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public void DeviceConfigDto_RfidDefaultsAndNormalization_WorkAsExpected()
    {
        var parsed = DeviceConfigDto.ParseOrDefault("""
            {
              "rfid": {
                "reader": "USB-HID",
                "device_path": " /dev/input/event3 ",
                "vendor_id": "0x08FF",
                "product_id": "9",
                "baud_rate": 115200,
                "uid_format": "REVERSE_HEX",
                "removal_timeout_seconds": 12.34
              }
            }
            """);

        Assert.Equal("usb-hid", parsed.Rfid.Reader);
        Assert.Equal("/dev/input/event3", parsed.Rfid.DevicePath);
        Assert.Equal("08ff", parsed.Rfid.VendorId);
        Assert.Equal("0009", parsed.Rfid.ProductId);
        Assert.Equal(115200, parsed.Rfid.BaudRate);
        Assert.Equal("reverse_hex", parsed.Rfid.UidFormat);
        Assert.Equal(12.3, parsed.Rfid.RemovalTimeoutSeconds);

        var clamped = DeviceConfigDto.ParseOrDefault("""
            {
              "rfid": {
                "reader": "unknown-reader",
                "device_path": "   ",
                "vendor_id": "ZZZZ",
                "product_id": "12345",
                "baud_rate": 9999999,
                "uid_format": "weird",
                "removal_timeout_seconds": -5
              }
            }
            """);

        Assert.Equal("auto", clamped.Rfid.Reader);
        Assert.Null(clamped.Rfid.DevicePath);
        Assert.Null(clamped.Rfid.VendorId);
        Assert.Null(clamped.Rfid.ProductId);
        Assert.Equal(921600, clamped.Rfid.BaudRate);
        Assert.Equal("auto", clamped.Rfid.UidFormat);
        Assert.Equal(0.0, clamped.Rfid.RemovalTimeoutSeconds);
    }

    [Fact]
    public void RfidTagParser_NormalizesHexReverseHexAndDecimalWithMfrc522Parity()
    {
        var expected4Byte = Mfrc522HardwareReader.ConvertUidBytesToSimpleMfrc522Decimal([0x12, 0x34, 0x56, 0x78]);
        Assert.Equal("78187493384", expected4Byte);

        Assert.Equal(expected4Byte, RfidTagParser.NormalizeRawTag("12:34:56:78", "auto"));
        Assert.Equal(expected4Byte, RfidTagParser.NormalizeRawTag("0x12345678", "hex"));
        Assert.Equal(expected4Byte, RfidTagParser.NormalizeRawTag("78:56:34:12", "reverse_hex"));
        Assert.Equal(expected4Byte, RfidTagParser.NormalizeRawTag("78563412", "reverse_hex"));

        // 7-byte UID matches both direct and byte-reversed formats
        Assert.Equal("584193293077", RfidTagParser.NormalizeRawTag("04:A2:3B:5C:11:22:33", "hex"));
        Assert.Equal("584193293077", RfidTagParser.NormalizeRawTag("3322115C3BA204", "reverse_hex"));

        // Decimal mode preserves pure decimals without treating 8 digits as hex
        Assert.Equal("12345678", RfidTagParser.NormalizeRawTag("0012345678", "decimal"));
        Assert.Equal("0", RfidTagParser.NormalizeRawTag("0000", "decimal"));
        Assert.Equal("78187493384", RfidTagParser.NormalizeRawTag("\x02" + "0078187493384\r\n\x03", "auto"));
        Assert.Null(RfidTagParser.NormalizeRawTag("  \r\n\0 ", "auto"));
    }

    [Theory]
    [InlineData(24)]
    [InlineData(16)]
    public void EvdevKeyDecoder_DecodesBoth64BitAnd32BitInputEventsAcrossChunks(int eventSize)
    {
        var decoder = new EvdevKeyDecoder(eventSize);
        var bytes = new List<byte>();

        void AddKey(ushort code, int value)
        {
            var buf = new byte[eventSize];
            var headerOffset = eventSize == 24 ? 16 : 8;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(headerOffset, 2), 1); // EV_KEY
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(headerOffset + 2, 2), code);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(headerOffset + 4, 4), value);
            bytes.AddRange(buf);
        }

        // Emulate "04:A2" + Backspace + "2" + KP_Enter -> "04:A2"
        AddKey(11, 1); // '0'
        AddKey(11, 0);
        AddKey(5, 1);  // '4'
        AddKey(5, 2);  // autorepeat ignored
        AddKey(5, 0);
        AddKey(42, 1); // LeftShift down
        AddKey(39, 1); // ';' + Shift -> ':'
        AddKey(39, 0);
        AddKey(30, 1); // 'a' + Shift -> 'A'
        AddKey(30, 0);
        AddKey(42, 0); // LeftShift up
        AddKey(3, 1);  // '2'
        AddKey(3, 0);
        AddKey(14, 1); // Backspace deletes '2'
        AddKey(80, 1); // KP_2 -> '2'
        AddKey(96, 1); // KP_Enter flushes line

        var span = bytes.ToArray().AsSpan();
        var emitted = new List<string>();
        // Feed in odd 7-byte slices to verify partial-event buffering
        for (var i = 0; i < span.Length; i += 7)
        {
            var len = Math.Min(7, span.Length - i);
            emitted.AddRange(decoder.FeedBytes(span.Slice(i, len)));
        }

        Assert.Single(emitted);
        Assert.Equal("04:A2", emitted[0]);
    }

    [Fact]
    public void SerialTagStreamParser_ParsesAsciiLinesAndRdm6300XorFrames()
    {
        var parser = new SerialTagStreamParser();

        // Build valid RDM6300 frame: 0x02 + "0F01A2B3C4" + checksum + 0x03
        // XOR = 0x0F ^ 0x01 ^ 0xA2 ^ 0xB3 ^ 0xC4 = 0xDB
        var validRdm = "\x02" + "0F01A2B3C4DB" + "\x03";
        // Bad checksum (DC instead of DB)
        var invalidRdm = "\x02" + "0F01A2B3C4DC" + "\x03";
        var ascii = "12:34:56:78\r\n" + "\x02" + "9988776655" + "\x03";

        var combined = Encoding.ASCII.GetBytes(validRdm + invalidRdm + ascii);
        var half = combined.Length / 2;

        var results = new List<string>();
        results.AddRange(parser.Feed(combined.AsSpan(0, half)));
        results.AddRange(parser.Feed(combined.AsSpan(half)));

        Assert.Equal(3, results.Count);
        Assert.Equal("0F01A2B3C4", results[0]);
        Assert.Equal("12:34:56:78", results[1]);
        Assert.Equal("9988776655", results[2]);
    }

    [Fact]
    public void RfidService_OneShotReader_RespectsZeroAndPositiveRemovalTimeoutHeuristic()
    {
        // Case 1: removalTimeout = 0 -> keeps tag indefinitely until replaced
        var readerZero = new OneShotFakeReader();
        var placedZero = new List<string>();
        var removedZero = 0;
        var svcZero = new RfidService(
            onTagPlaced: placedZero.Add,
            onTagRemoved: _ => removedZero++,
            nonRemovalTimeoutSeconds: 0,
            reader: readerZero);

        readerZero.PushTag("111");
        svcZero.ProcessPollSample(readerZero.ReadUidNoBlock(), 10.0);
        svcZero.ProcessPollSample(readerZero.ReadUidNoBlock(), 1000.0);
        Assert.True(svcZero.TagPresent);
        Assert.Equal("111", svcZero.CurrentTagId);
        Assert.Equal(0, removedZero);

        // Same tag scanned again keeps it present without firing duplicate placement
        readerZero.PushTag("111");
        svcZero.ProcessPollSample(readerZero.ReadUidNoBlock(), 1001.0);
        Assert.Single(placedZero);

        // New tag immediately switches
        readerZero.PushTag("222");
        svcZero.ProcessPollSample(readerZero.ReadUidNoBlock(), 1002.0);
        Assert.Equal(["111", "222"], placedZero);
        Assert.Equal("222", svcZero.CurrentTagId);

        // Case 2: removalTimeout = 10s -> refreshes on re-read and fires removal after 10s silence
        var readerTimeout = new OneShotFakeReader();
        var placedTimeout = new List<string>();
        var removedIds = new List<string>();
        var svcTimeout = new RfidService(
            onTagPlaced: placedTimeout.Add,
            onTagRemoved: removedIds.Add,
            nonRemovalTimeoutSeconds: 10.0,
            reader: readerTimeout);

        readerTimeout.PushTag("AAA");
        svcTimeout.ProcessPollSample(readerTimeout.ReadUidNoBlock(), 50.0);
        svcTimeout.ProcessPollSample(readerTimeout.ReadUidNoBlock(), 58.0);
        Assert.True(svcTimeout.TagPresent);
        Assert.Empty(removedIds);

        // Re-scan at t=58 resets timeout deadline to t=68
        readerTimeout.PushTag("AAA");
        svcTimeout.ProcessPollSample(readerTimeout.ReadUidNoBlock(), 58.0);
        svcTimeout.ProcessPollSample(readerTimeout.ReadUidNoBlock(), 67.5);
        Assert.True(svcTimeout.TagPresent);

        svcTimeout.ProcessPollSample(readerTimeout.ReadUidNoBlock(), 68.5);
        Assert.False(svcTimeout.TagPresent);
        Assert.Equal(["AAA"], removedIds);
    }

    [Fact]
    public void RfidReaderFactory_AutoModePrefersUsbHidThenUsbSerialThenRc522ThenNull()
    {
        var hid = new OneShotFakeReader();
        var serial = new OneShotFakeReader();
        var rc522 = new OneShotFakeReader();

        var probesAll = new RfidReaderProbes
        {
            TryCreateUsbHid = _ => hid,
            TryCreateUsbSerial = _ => serial,
            TryCreateRc522 = () => rc522
        };
        Assert.Same(hid, RfidReaderFactory.CreateReader(new RfidConfigDto { Reader = "auto" }, probes: probesAll));

        var probesNoHid = new RfidReaderProbes
        {
            TryCreateUsbHid = _ => null,
            TryCreateUsbSerial = _ => serial,
            TryCreateRc522 = () => rc522
        };
        Assert.Same(serial, RfidReaderFactory.CreateReader(new RfidConfigDto { Reader = "auto" }, probes: probesNoHid));

        var probesOnlyRc522 = new RfidReaderProbes
        {
            TryCreateUsbHid = _ => null,
            TryCreateUsbSerial = _ => null,
            TryCreateRc522 = () => rc522
        };
        Assert.Same(rc522, RfidReaderFactory.CreateReader(new RfidConfigDto { Reader = "auto" }, probes: probesOnlyRc522));

        var probesNone = new RfidReaderProbes
        {
            TryCreateUsbHid = _ => null,
            TryCreateUsbSerial = _ => null,
            TryCreateRc522 = () => null
        };
        Assert.Null(RfidReaderFactory.CreateReader(new RfidConfigDto { Reader = "auto" }, probes: probesNone));
    }

    [Fact]
    public void RfidReaderFactory_RespectsExplicitModesAndSimulated()
    {
        var hid = new OneShotFakeReader();
        var serial = new OneShotFakeReader();
        var rc522 = new OneShotFakeReader();
        var sim = new OneShotFakeReader();

        var probes = new RfidReaderProbes
        {
            TryCreateUsbHid = _ => hid,
            TryCreateUsbSerial = _ => serial,
            TryCreateRc522 = () => rc522,
            CreateSimulated = _ => sim
        };

        Assert.Same(serial, RfidReaderFactory.CreateReader(new RfidConfigDto { Reader = "usb-serial" }, probes: probes));
        Assert.Same(rc522, RfidReaderFactory.CreateReader(new RfidConfigDto { Reader = "rc522" }, probes: probes));
        Assert.Same(hid, RfidReaderFactory.CreateReader(new RfidConfigDto { Reader = "usb-hid" }, probes: probes));
        Assert.Null(RfidReaderFactory.CreateReader(new RfidConfigDto { Reader = "simulated" }, probes: probes));
        Assert.Same(sim, RfidReaderFactory.CreateReader(new RfidConfigDto { Reader = "usb-hid" }, enableSimulator: true, probes: probes));
    }

    [Fact]
    public void UsbHidRfidReader_DiscoverDevice_ProtectsRegularKeyboardsInAutoModeAndMatchesVidPid()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/sys/class/input/event0/device/id/vendor"] = "046d\n",
            ["/sys/class/input/event0/device/id/product"] = "c31c\n",
            ["/sys/class/input/event0/device/id/bustype"] = "0003\n",
            ["/sys/class/input/event0/device/name"] = "Logitech USB Keyboard\n",
            ["/sys/class/input/event0/device/capabilities/ev"] = "120013\n",

            ["/sys/class/input/event1/device/id/vendor"] = "ffff\n",
            ["/sys/class/input/event1/device/id/product"] = "0035\n",
            ["/sys/class/input/event1/device/id/bustype"] = "0003\n",
            ["/sys/class/input/event1/device/name"] = "Sycreader RFID Technology Co., Ltd\n",
            ["/sys/class/input/event1/device/capabilities/ev"] = "120013\n"
        };

        string? ReadText(string p) => files.GetValueOrDefault(p);
        bool DirExists(string d) => d is "/sys/class/input";
        bool PathExists(string p) => p is "/dev/input/event0" or "/dev/input/event1";
        string[] GetDirs(string d, string _) => d == "/sys/class/input"
            ? ["/sys/class/input/event0", "/sys/class/input/event1"]
            : [];

        // Auto mode picks RFID-named reader even when a Logitech keyboard is event0
        var discoveredAuto = UsbHidRfidReader.DiscoverDevice(
            new RfidConfigDto { Reader = "auto" },
            PathExists, DirExists, (_, _) => [], GetDirs, ReadText, _ => null);
        Assert.Equal("/dev/input/event1", discoveredAuto);

        // Auto mode refuses to grab generic Logitech keyboard when no RFID reader is present
        var discoveredKeyboardOnly = UsbHidRfidReader.DiscoverDevice(
            new RfidConfigDto { Reader = "auto" },
            p => p == "/dev/input/event0",
            DirExists, (_, _) => [], (_, _) => ["/sys/class/input/event0"], ReadText, _ => null);
        Assert.Null(discoveredKeyboardOnly);

        // Explicit VID/PID selects matching device directly
        var discoveredByVid = UsbHidRfidReader.DiscoverDevice(
            new RfidConfigDto { VendorId = "046d", ProductId = "c31c" },
            PathExists, DirExists, (_, _) => [], GetDirs, ReadText, _ => null);
        Assert.Equal("/dev/input/event0", discoveredByVid);
    }

    [Fact]
    public void UsbSerialRfidReader_DiscoverPort_SelectsUsbSerialOverBuiltInPorts()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/sys/class/tty/ttyUSB0/device/../../idVendor"] = "1a86\n",
            ["/sys/class/tty/ttyUSB0/device/../../idProduct"] = "7523\n"
        };

        var discovered = UsbSerialRfidReader.DiscoverPort(
            new RfidConfigDto { Reader = "auto", VendorId = "1a86", ProductId = "7523" },
            isLinux: true,
            pathExists: p => p == "/dev/ttyUSB0",
            directoryExists: d => d is "/dev/serial/by-id" or "/dev",
            getFiles: (d, pat) => d == "/dev/serial/by-id"
                ? ["/dev/serial/by-id/usb-1a86_USB_Serial-if00-port0"]
                : pat == "ttyUSB*" ? ["/dev/ttyUSB0"] : [],
            readFileText: p => files.GetValueOrDefault(p),
            resolveSymlinkTarget: s => s.Contains("1a86") ? "/dev/ttyUSB0" : null,
            getSerialPortNames: () => []);

        Assert.Equal("/dev/ttyUSB0", discovered);
    }
}
