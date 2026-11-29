"""Synthetic replay of the bundled P 1400 bridge, with no device or captures required."""

import json
import struct
import sys
import unittest
from collections import deque
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "src" / "DAQ.CalibrationStudio.Instruments" / "PeakTech"))

import libusb0_windows as usb
import peaktech_p1400 as protocol
import studio_bridge


def make_header():
    return {
        "MODEL": "102200103", "IDN": ",P1400,SYNTHETIC,V0.TEST",
        "RUNSTATUS": "AUTO", "DATATYPE": "SCREEN",
        "SAMPLE": {"DATALEN": 4, "FULLSCREEN": 4, "SLOWMOVE": -1},
        "TIMEBASE": {"SCALE": "500us"},
        "CHANNEL": [
            {"NAME": "CH1", "DISPLAY": "ON", "SCALE": "500mV", "PROBE": "10X",
             "OFFSET": 1, "COUPLING": "DC", "INVERSE": "OFF"},
            {"NAME": "CH2", "DISPLAY": "ON", "SCALE": "1.00 V", "PROBE": "1X",
             "OFFSET": -2, "COUPLING": "AC", "INVERSE": "OFF"},
        ],
        "Trig": {"Type": "EDGE", "Sweep": "AUTO", "Items": {"Channel": "CH2", "Edge": "FALL", "Level": "3.50V"}},
    }


class Replay:
    def __init__(self, header, *later_headers):
        def header_packet(value):
            payload = json.dumps(value).encode("ascii").ljust(828, b" ")
            return struct.pack("<I", len(payload)) + payload

        self.packet_sizes = []
        self.responses = {
            protocol.HEADER_QUERY: header_packet(header),
            protocol.CH1_QUERY: struct.pack("<Ihhhh", 8, 24, 8, 40, 32),
            protocol.CH2_QUERY: struct.pack("<Ihhhh", 8, -8, -16, 0, -8),
        }
        self.writes = []
        self.pending = b""
        self.queued = deque()
        self.headers = deque(header_packet(value) for value in (header, *later_headers))

    def bulk_write(self, request, timeout_ms):
        self.writes.append(request)
        packet = self.headers.popleft() if request == protocol.HEADER_QUERY and self.headers else self.responses[request]
        self.queued.append(packet)
        return len(request)

    def bulk_read(self, size, timeout_ms):
        self.packet_sizes.append(size)
        if not self.pending:
            self.pending = self.queued.popleft()
        if len(self.pending) % 64 == 0 and size > len(self.pending):
            raise TimeoutError("Synthetic exact USB boundary: no short packet")
        chunk, self.pending = self.pending[:size], self.pending[size:]
        return chunk


class PeakTechBridgeTests(unittest.TestCase):
    def test_dual_channel_capture_and_split_packet_length(self):
        transport = Replay(make_header())
        ch1, ch2 = studio_bridge.capture(transport)
        self.assertEqual([64, 768, 1024, 1024], transport.packet_sizes)
        self.assertEqual((1, 2), (ch1["Channel"], ch2["Channel"]))
        self.assertEqual((0.0, 0.3), tuple(round(value, 5) for value in ch1["MinimumVolts"]))
        self.assertEqual((0.02, 0.04), ch2["MaximumVolts"])
        self.assertAlmostEqual(0.0038, ch2["Seconds"][1])
        self.assertFalse(transport.pending)

    def test_live_capture_queues_both_channels_and_only_returns_visible_traces(self):
        header = make_header()
        header["CHANNEL"][1]["DISPLAY"] = "OFF"
        transport = Replay(header)
        frames = studio_bridge.capture_live(transport, "V1.2.1")
        first = next(frames)
        expected = [protocol.HEADER_QUERY]
        for count in studio_bridge.LIVE_FRAME_GROUPS:
            expected.extend([protocol.CH1_QUERY, protocol.CH2_QUERY] * count)
            expected.append(protocol.HEADER_QUERY)
        self.assertEqual(expected, transport.writes)
        self.assertEqual([1], [trace["Channel"] for trace in first["Traces"]])
        self.assertTrue(first["Running"])
        self.assertFalse(first["Settings"]["Show2"])
        later = list(frames)
        self.assertEqual(sum(studio_bridge.LIVE_FRAME_GROUPS) - 1, len(later))
        self.assertTrue(all(frame["Traces"] == first["Traces"] for frame in later))
        self.assertFalse(transport.queued or transport.pending)

    def test_live_capture_discards_group_when_scale_changes(self):
        original = make_header()
        changed = make_header()
        changed["CHANNEL"][0]["SCALE"] = "1.00 V"
        changed["CHANNEL"][0]["FREQUENCE"] = 1000
        measured = make_header()
        measured["CHANNEL"][0]["SCALE"] = "1.00 V"
        measured["CHANNEL"][0]["FREQUENCE"] = 1001
        transport = Replay(original, changed, measured, measured)
        frames = list(studio_bridge.capture_live(transport, "V1.2.1"))
        self.assertEqual(sum(studio_bridge.LIVE_FRAME_GROUPS[1:]), len(frames))
        self.assertTrue(all(frame["Settings"]["VoltsPerDiv1"] == 1.0 for frame in frames))
        self.assertFalse(transport.queued or transport.pending)

    def test_live_capture_reports_external_stop_and_drains(self):
        running = make_header()
        stopped = running | {"RUNSTATUS": "STOP"}
        transport = Replay(running, stopped, stopped, stopped)
        frames = list(studio_bridge.capture_live(transport, "V1.2.1"))
        self.assertEqual(1, len(frames))
        self.assertEqual([], frames[0]["Traces"])
        self.assertFalse(frames[0]["Running"])
        self.assertFalse(transport.queued or transport.pending)

    def test_live_capture_reuses_verified_header_for_the_next_batch(self):
        transport = Replay(make_header())
        with patch.object(studio_bridge, "respond") as respond:
            first_header = studio_bridge.respond_live(transport, "V1.2.1", None)
            self.assertEqual(make_header(), json.loads(first_header))
            start = len(transport.writes)
            last_header = studio_bridge.respond_live(transport, "V1.2.1", first_header)
        self.assertEqual(first_header, last_header)
        self.assertEqual(protocol.CH1_QUERY, transport.writes[start])
        self.assertEqual(2 * sum(studio_bridge.LIVE_FRAME_GROUPS), respond.call_count)
        self.assertFalse(transport.queued or transport.pending)

    def test_live_capture_drains_queued_blocks_after_decode_error(self):
        header = make_header()
        header["CHANNEL"][0]["INVERSE"] = "ON"
        transport = Replay(header)
        with self.assertRaisesRegex(ValueError, "invertiertes CH1"):
            list(studio_bridge.capture_live(transport, "V1.2.1"))
        self.assertFalse(transport.queued or transport.pending)
        _, data, _ = studio_bridge.header(transport)
        self.assertEqual("AUTO", data["RUNSTATUS"])

    def test_live_capture_keeps_sequential_reads_on_other_firmware(self):
        header = make_header()
        header["CHANNEL"][1]["DISPLAY"] = "OFF"
        transport = Replay(header)
        frames = list(studio_bridge.capture_live(transport, "V0.TEST"))
        self.assertEqual(1, len(frames))
        self.assertEqual([protocol.HEADER_QUERY, protocol.CH1_QUERY], transport.writes)

    def test_reads_settings_from_header(self):
        result = studio_bridge.settings(make_header())
        self.assertEqual(0.0005, result["TimePerDiv"])
        self.assertEqual(1.0, result["VoltsPerDiv2"])
        self.assertEqual("AC", result["Coupling2"])
        self.assertFalse(result["Rising"])

    def test_does_not_decode_unverified_inverted_channel(self):
        header = make_header()
        header["CHANNEL"][1]["INVERSE"] = "ON"
        with self.assertRaisesRegex(protocol.ProtocolError, "invertiertes CH2"):
            studio_bridge.capture(Replay(header))

    def test_refuses_unverified_setting_before_writing(self):
        header = make_header()
        transport = Replay(header)
        desired = studio_bridge.settings(header) | {"TimePerDiv": 0.123}
        with self.assertRaisesRegex(ValueError, "Einstellbare Werte"):
            studio_bridge.configure(transport, desired)
        self.assertEqual([protocol.HEADER_QUERY], transport.writes)

    def test_stopped_configuration_requires_run_before_changing_scale(self):
        header = make_header() | {"RUNSTATUS": "STOP"}
        transport = Replay(header)
        desired = studio_bridge.settings(header) | {"VoltsPerDiv2": 0.5}
        with self.assertRaisesRegex(ValueError, "Erfassung starten"):
            studio_bridge.configure(transport, desired)
        self.assertEqual([protocol.HEADER_QUERY], transport.writes)

    def test_memory_capture_decodes_each_channel_using_its_own_calibration(self):
        screen = make_header() | {"RUNSTATUS": "STOP"}
        memory = screen | {"DATATYPE": "WAVEDEPMEM", "SAMPLE": {"DATALEN": 2, "SAMPLERATE": "(1MS/s)"}}

        def block(data):
            return struct.pack("<I", len(data)) + data

        payload = block(json.dumps(memory).encode("ascii"))
        payload += block(struct.pack("<hh", 8, 24))
        payload += block(struct.pack("<hh", -16, 0))
        transport = Replay(screen)
        transport.responses[protocol.MEMORY_QUERY] = block(payload)

        first, second = studio_bridge.capture_memory(transport)
        self.assertEqual([0.0, 1e-6], first["Seconds"])
        self.assertEqual([0.0, 0.2], first["Volts"])
        self.assertEqual([0.0, 0.04], second["Volts"])
        self.assertEqual([protocol.HEADER_QUERY, protocol.MEMORY_QUERY], transport.writes)
        with self.assertRaises(protocol.ProtocolError):
            protocol.decode_memory(payload[:-1], screen["IDN"])

    def test_single_from_stop_sends_run_before_switching_to_single(self):
        before = make_header() | {"RUNSTATUS": "STOP"}
        after = before | {"Trig": before["Trig"] | {"Sweep": "SINGlE"}}
        with (
            patch.object(studio_bridge, "header", side_effect=[(b"", before, {}), (b"", after, {})]),
            patch.object(studio_bridge, "write") as write,
        ):
            transport = object()
            studio_bridge.control(transport, "Single")
        self.assertEqual(
            [(transport, ":RUNning RUN"), (transport, ":TRIGger:SINGle:Sweep Single")],
            [call.args for call in write.call_args_list],
        )


class ScopeDiscoveryTests(unittest.TestCase):
    def test_discovers_and_opens_scope_with_another_device_using_same_usb_id(self):
        descriptor = SimpleNamespace(iProduct=1, iSerialNumber=2)
        generator = SimpleNamespace(contents=SimpleNamespace(descriptor=descriptor))
        scope = SimpleNamespace(contents=SimpleNamespace(descriptor=descriptor))
        dll = Mock()
        dll.usb_open.side_effect = lambda device: 10 if device is generator else 20
        dll.usb_claim_interface.return_value = 0
        dll.usb_release_interface.return_value = 0
        dll.usb_close.return_value = 0

        def descriptor_string(handle, index, buffer, size):
            value = {
                (10, 1): b"Waveform Generator",
                (20, 1): b"Oscilloscope",
                (20, 2): b"SCOPE-001",
            }[handle, index]
            buffer.value = value
            return len(value)

        dll.usb_get_string_simple.side_effect = descriptor_string
        with (
            patch.object(usb, "_load_dll", return_value=dll),
            patch.object(usb, "_find_devices", return_value=[generator, scope]),
            patch.object(usb, "_find_interface", return_value=0),
        ):
            self.assertEqual(usb.discover_p1400(), ["SCOPE-001"])
            with usb.open_p1400("SCOPE-001") as transport:
                self.assertEqual(transport.handle, 20)
            with self.assertRaises(usb.UsbError):
                with usb.open_p1400("GENERATOR-001"):
                    self.fail("A generator must not be opened as an oscilloscope")

        dll.usb_claim_interface.assert_called_once_with(20, 0)


if __name__ == "__main__":
    unittest.main()
