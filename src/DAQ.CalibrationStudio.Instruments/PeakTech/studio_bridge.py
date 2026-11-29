"""Line-delimited JSON bridge for one explicitly selected P 1400 session."""

from __future__ import annotations

import base64
import json
import math
import re
import struct
import sys
import time

from libusb0_windows import discover_p1400, open_p1400
from peaktech_p1400 import (
    CH1_QUERY, CH2_QUERY, DEFAULT_TIMEOUT_MS, HEADER_QUERY, MAX_CHANNEL_BYTES, MAX_HEADER_BYTES,
    MEMORY_QUERY, TIME_UNITS, ProtocolError, _query, _read_response, _scale, _send_query,
    decode_memory, decode_waveform, parse_header,
)

SCREEN_CHANNELS = {"CH1": CH1_QUERY, "CH2": CH2_QUERY}
# V1.2.1 preserves order for a closed batch of this size. Submitting additional
# writes while replies are pending can lose replies.
LIVE_FRAME_GROUPS = (7, 7, 8)


def header(transport):
    payload = _query(transport, HEADER_QUERY, DEFAULT_TIMEOUT_MS)
    data, identity = decode_header(payload)
    return payload, data, identity


def decode_header(payload):
    try:
        data = json.loads(payload)
        _, model, serial, firmware = data["IDN"].split(",")
        if (model, data["MODEL"]) != ("P1400", "102200103"):
            raise ProtocolError("Das Gerät meldet kein P 1400.")
    except (TypeError, KeyError, UnicodeError, ValueError) as exc:
        raise ProtocolError("Ungültige Modellkennung im P 1400-Header.") from exc
    return data, {"Model": model, "Serial": serial or None, "Firmware": firmware or None}


def settings(data):
    channels = {channel["NAME"]: channel for channel in data["CHANNEL"]}
    trigger = data["Trig"]
    items = trigger["Items"]
    level = re.fullmatch(r"([+-]?\d+(?:\.\d+)?)\s*(m?V)", items.get("Level", ""), re.IGNORECASE)
    if trigger.get("Type", "").upper() != "EDGE":
        raise ValueError("Bitte am P 1400 den Flankentrigger auswählen.")
    if not level or items["Channel"] not in ("CH1", "CH2") or items["Edge"].upper() not in ("RISE", "FALL"):
        raise ProtocolError("Ungültige Flankentriggereinstellungen im Geräteheader.")
    return {
        "TimePerDiv": _scale(data["TIMEBASE"]["SCALE"], TIME_UNITS, "TIMEBASE.SCALE"),
        "VoltsPerDiv1": _scale(channels["CH1"]["SCALE"], {"mv": 0.001, "v": 1}, "CH1.SCALE"),
        "VoltsPerDiv2": _scale(channels["CH2"]["SCALE"], {"mv": 0.001, "v": 1}, "CH2.SCALE"),
        "TriggerChannel": int(items["Channel"][-1]),
        "TriggerLevel": float(level[1]) * (0.001 if level[2].lower() == "mv" else 1),
        "Rising": items["Edge"].upper() == "RISE",
        "Coupling1": channels["CH1"]["COUPLING"].upper(),
        "Coupling2": channels["CH2"]["COUPLING"].upper(),
        "Show1": channels["CH1"]["DISPLAY"].upper() == "ON",
        "Show2": channels["CH2"]["DISPLAY"].upper() == "ON",
        "Probe1": channels["CH1"]["PROBE"].upper(),
        "Probe2": channels["CH2"]["PROBE"].upper(),
        "AcquisitionMode": data["SAMPLE"].get("TYPE", "Sample").title(),
    }


def equivalent(a, b):
    return math.isclose(a, b, rel_tol=1e-6, abs_tol=1e-9) if type(a) is float else a == b


def write(transport, command):
    data = command.encode("ascii")
    if transport.bulk_write(data, DEFAULT_TIMEOUT_MS) != len(data):
        raise ProtocolError("Der Oszilloskopbefehl wurde nur teilweise übertragen.")
    # Readback after a 600 ms delay succeeded in the historical physical tests.
    time.sleep(0.6)


def configure(transport, desired):
    _, data, _ = header(transport)
    current = settings(data)
    changed = {key for key in current if desired.get(key) is not None and not equivalent(current[key], desired[key])}
    if not changed:
        return
    if "Show1" in changed:
        raise ValueError("CH1 am Frontpanel ein- oder ausblenden.")
    if data["RUNSTATUS"].upper() == "STOP" and changed.intersection({
        "TimePerDiv", "VoltsPerDiv1", "VoltsPerDiv2", "Coupling1", "Coupling2",
        "Probe1", "Probe2", "AcquisitionMode",
    }):
        raise ValueError("Für Zeitbasis, Kanaleinstellungen und Erfassungsmodus zuerst die Erfassung starten.")
    if ("Show2" in changed and desired["Show2"] and data["RUNSTATUS"].upper() == "STOP"):
        raise ValueError("Vor dem Einblenden von CH2 die Erfassung starten.")
    supported_times = {5e-6: "5us", 50e-6: "50us", 0.0001: "100us", 0.0005: "500us",
                       0.001: "1.0ms", 0.002: "2.0ms"}
    supported_scales = {0.2: "200 mV", 0.5: "500 mV", 1.0: "1.00 V"}
    supported_levels = {-0.5: "-0.5001V", 0.0: "+0.0001V", 2.5: "+2.5001V", 3.5: "+3.5001V"}
    supported_couplings = {"AC": "AC", "DC": "DC", "GND": "Gnd"}
    supported_probes = {"1X", "10X"}
    supported_modes = {"Sample": "sample", "Peak": "peak", "Average": "average"}
    trig_ch = desired["TriggerChannel"]
    if trig_ch not in (1, 2):
        raise ValueError("Triggerquelle muss CH1 oder CH2 sein.")
    commands = []
    if "Show2" in changed and desired["Show2"]:
        commands.append(":CH2:DISPlay on")
    try:
        if "TimePerDiv" in changed:
            commands.append(":HORIzontal:Scale " + supported_times[desired["TimePerDiv"]])
        for channel in (1, 2):
            scale = f"VoltsPerDiv{channel}"
            coupling = f"Coupling{channel}"
            probe = f"Probe{channel}"
            if probe in changed:
                if desired[probe] not in supported_probes:
                    raise ValueError("Tastkopffaktor 1X oder 10X wählen.")
                commands.append(f":CH{channel}:PROBe " + desired[probe])
            if scale in changed:
                commands.append(f":CH{channel}:Scale " + supported_scales[desired[scale]])
            if coupling in changed:
                commands.append(f":CH{channel}:COUPling " + supported_couplings[desired[coupling]])
        if "TriggerChannel" in changed:
            commands.append(f":TRIGger:SINGle:EDGE:SOURce CH{trig_ch}")
        if "Rising" in changed:
            commands.append(":TRIGger:SINGle:EDGE " + ("RISE" if desired["Rising"] else "FALL"))
        if "TriggerLevel" in changed:
            commands.append(":TRIGger:SINGle:EDGe:LEVel " + supported_levels[desired["TriggerLevel"]])
        if "AcquisitionMode" in changed:
            commands.append(":ACQUire:Mode " + supported_modes[desired["AcquisitionMode"]])
    except KeyError as exc:
        raise ValueError(
            "Einstellbare Werte sind 5/50/100/500 µs oder 1/2 ms je Teilung, "
            "0,2/0,5/1 V je Teilung, AC/DC/GND und Triggerpegel −0,5/0/2,5/3,5 V."
        ) from exc
    if "Show2" in changed and not desired["Show2"]:
        commands.append(":CH2:DISPlay off")
    for command in commands:
        write(transport, command)
    _, data, _ = header(transport)
    actual = settings(data)
    unmatched = [key for key in current if not equivalent(actual[key], desired.get(key) if key in changed else current[key])]
    if unmatched:
        raise ValueError("Rücklesung weicht ab: " + ", ".join(unmatched) + ".")


def control(transport, action):
    _, data, _ = header(transport)
    if action == "Run":
        if data["Trig"].get("Sweep", "").upper() == "SINGLE":
            write(transport, ":TRIGger:SINGle:Sweep Auto")
        write(transport, ":RUNning RUN")
    elif action == "Stop":
        write(transport, ":RUNning STOP")
    elif action == "Single":
        if data["RUNSTATUS"].upper() == "STOP":
            write(transport, ":RUNning RUN")
        # On the P 1400, the sweep command arms the single acquisition.
        # A subsequent RUN command changes the sweep back to Auto.
        write(transport, ":TRIGger:SINGle:Sweep Single")
    else:
        raise ValueError("Unbekannte Oszilloskopaktion.")
    _, after, _ = header(transport)
    stopped = after["RUNSTATUS"].upper() == "STOP"
    if action == "Single":
        if after["Trig"].get("Sweep", "").upper() != "SINGLE":
            raise ValueError("Das Gerät meldet den Einzeltriggermodus nicht zurück.")
    elif stopped != (action == "Stop"):
        raise ValueError("Der rückgelesene Aufnahmestatus weicht von der Auswahl ab.")


def screen_traces(payload, data, load_channel):
    active = [channel["NAME"] for channel in data["CHANNEL"] if channel["DISPLAY"].upper() == "ON"]
    if not active or any(name not in SCREEN_CHANNELS for name in active) or len(active) != len(set(active)):
        raise ValueError("Mindestens ein gültiger Kanal muss am Oszilloskop sichtbar sein.")
    traces = []
    for name in active:
        parsed = parse_header(payload, channel_name=name)
        block = load_channel(name, parsed.payload_bytes)
        trace = decode_waveform(block, parsed)
        seconds, minimum, maximum = zip(*trace.rows)
        traces.append({
            "Channel": int(name[-1]),
            "Seconds": seconds,
            "Volts": [(lo + hi) / 2 for lo, hi in zip(minimum, maximum)],
            "MinimumVolts": minimum,
            "MaximumVolts": maximum,
        })
    return traces


def read_screen(transport, payload, data):
    return screen_traces(payload, data, lambda name, size: _query(
        transport, SCREEN_CHANNELS[name], DEFAULT_TIMEOUT_MS, size))


def capture(transport):
    payload, data, _ = header(transport)
    return read_screen(transport, payload, data)


def live_frame(data, traces, captured_at_ms=None):
    running = data["RUNSTATUS"].upper() != "STOP"
    try:
        actual = settings(data) | {"Running": running}
    except ValueError:
        # Waveforms are available with front-panel trigger modes that Studio cannot configure.
        actual = None
    return {
        "Traces": traces, "Running": running, "Settings": actual,
        "CapturedAtMs": captured_at_ms if captured_at_ms is not None else time.time_ns() // 1_000_000,
    }


def screen_configuration(data):
    # FREQUENCE is a live measurement and can legitimately change within a group.
    channels = [{key: value for key, value in channel.items() if key != "FREQUENCE"} for channel in data["CHANNEL"]]
    return (data["IDN"], data["DATATYPE"], data["TIMEBASE"], data["SAMPLE"], data["Trig"], channels)


def capture_live(transport, firmware, previous_header=None):
    if firmware != "V1.2.1":
        payload, data, _ = header(transport)
        yield live_frame(data, read_screen(transport, payload, data))
        return

    # An end header also serves as the start header of the next group.
    if previous_header is None:
        _send_query(transport, HEADER_QUERY, DEFAULT_TIMEOUT_MS)
    for frame_count in LIVE_FRAME_GROUPS:
        for _ in range(frame_count):
            _send_query(transport, CH1_QUERY, DEFAULT_TIMEOUT_MS)
            _send_query(transport, CH2_QUERY, DEFAULT_TIMEOUT_MS)
        _send_query(transport, HEADER_QUERY, DEFAULT_TIMEOUT_MS)

    deadline = time.monotonic() + 4

    def read(query):
        limit = MAX_HEADER_BYTES if query == HEADER_QUERY else MAX_CHANNEL_BYTES
        return _read_response(transport, query, deadline, exact=True, maximum=limit)

    start = previous_header if previous_header is not None else read(HEADER_QUERY)
    error = None
    reported_stop = False
    for frame_count in LIVE_FRAME_GROUPS:
        frames = []
        for _ in range(frame_count):
            channels = {"CH1": read(CH1_QUERY), "CH2": read(CH2_QUERY)}
            frames.append((channels, time.time_ns() // 1_000_000))
        end = read(HEADER_QUERY)
        previous, start = start, end
        try:
            first, _ = decode_header(previous)
            last, _ = decode_header(end)
            if last["RUNSTATUS"].upper() == "STOP":
                if not reported_stop:
                    reported_stop = True
                    yield live_frame(last, [])
                continue
            if (first["RUNSTATUS"].upper() == "STOP"
                    or screen_configuration(first) != screen_configuration(last)):
                continue
            for channels, captured_at in frames:
                traces = screen_traces(end, last, lambda name, _: channels[name])
                yield live_frame(last, traces, captured_at)
        except (KeyError, TypeError, ValueError) as exc:
            # Drain the replies already queued before reporting a decode failure.
            error = exc
    if error is not None:
        raise ValueError(str(error)) from error
    return start


def capture_memory(transport):
    _, data, _ = header(transport)
    if data["RUNSTATUS"].upper() != "STOP":
        raise ValueError("Für den Tiefenspeicher die Oszilloskop-Erfassung stoppen.")
    if not any(channel["DISPLAY"].upper() == "ON" for channel in data["CHANNEL"]):
        raise ValueError("Mindestens einen Kanal am Oszilloskop einblenden.")
    payload = _query(transport, MEMORY_QUERY, DEFAULT_TIMEOUT_MS)
    return decode_memory(payload, data["IDN"])


def capture_screenshot(transport):
    size = 54 + 800 * 480 * 3
    bitmap = _query(transport, b":DATA:WAVE:SCREEN:BMP?\r\n", 10000, expected=size)
    # The firmware sends a separate bulk packet after the length-framed BMP.
    # Consume it before sending another command to the scope.
    if transport.bulk_read(64, DEFAULT_TIMEOUT_MS) != bytes.fromhex("36 94 11 2D 3E 0A"):
        raise ProtocolError("Unbekannter Abschluss des P-1400-Bildschirmabzugs.")
    if (bitmap[:2] != b"BM" or struct.unpack_from("<I", bitmap, 2)[0] != size
            or struct.unpack_from("<iiHH", bitmap, 18) != (800, 480, 1, 24)):
        raise ProtocolError("Ungültiger BMP-Bildschirmabzug des P 1400.")
    return base64.b64encode(bitmap).decode("ascii")


def respond(result=None, error=None):
    print(json.dumps({"result": result, "error": error}, allow_nan=False), flush=True)


def respond_live(transport, firmware, previous_header):
    frames = capture_live(transport, firmware, previous_header)
    while True:
        try:
            frame = next(frames)
        except StopIteration as end:
            return end.value
        respond(frame)


def session(transport):
    _, _, identity = header(transport)
    previous_header = None
    last_live_at = None
    respond(identity)
    for line in sys.stdin:
        try:
            request = json.loads(line)
            operation = request["operation"]
            if operation != "capture-live":
                previous_header = None
            if operation == "identify":
                _, _, identity = header(transport)
                respond(identity)
            elif operation == "settings":
                _, data, _ = header(transport)
                actual = settings(data)
                actual["Running"] = data["RUNSTATUS"].upper() != "STOP"
                respond(actual)
            elif operation == "configure":
                configure(transport, request["argument"])
                respond()
            elif operation == "control":
                control(transport, request["argument"])
                respond()
            elif operation == "capture":
                respond(capture(transport))
            elif operation == "capture-live":
                if last_live_at is None or time.monotonic() - last_live_at > 1:
                    previous_header = None
                if request.get("argument") is True:
                    previous_header, data, _ = header(transport)
                    if data["RUNSTATUS"].upper() == "STOP":
                        previous_header = None
                        respond()
                        continue
                previous_header = respond_live(transport, identity["Firmware"], previous_header)
                last_live_at = time.monotonic()
                respond()
            elif operation == "capture-memory":
                respond(capture_memory(transport))
            elif operation == "capture-screenshot":
                respond(capture_screenshot(transport))
            else:
                raise ValueError("Unbekannte PeakTech-Operation.")
        except (OSError, ProtocolError, TypeError, KeyError) as exc:
            respond(error={"message": str(exc), "fatal": True})
            return
        except ValueError as exc:
            previous_header = None
            respond(error={"message": str(exc), "fatal": False})


def main():
    try:
        if sys.argv[1:] == ["discover"]:
            respond(discover_p1400())
        elif len(sys.argv) == 3 and sys.argv[1] == "session":
            with open_p1400(sys.argv[2]) as transport:
                session(transport)
        else:
            raise ValueError("Erwartet: discover oder session <USB-Seriennummer>.")
    except (OSError, ValueError) as exc:
        respond(error={"message": str(exc), "fatal": True})
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
