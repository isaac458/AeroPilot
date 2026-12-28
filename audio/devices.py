"""Choose an available microphone and convert its PCM rate for transcription."""
from array import array


def input_devices():
    try:
        import sounddevice as sd
        hosts = sd.query_hostapis()
        return [(i, f"{d['name']} · {hosts[d['hostapi']]['name']}")
                for i, d in enumerate(sd.query_devices()) if d["max_input_channels"] > 0]
    except Exception:
        return []


def input_config(selected=-1):
    import sounddevice as sd
    devices = input_devices()
    if selected < 0:
        default = int(sd.default.device[0])
        if default >= 0 and any(i == default for i, _ in devices):
            selected = default
        elif len(devices) == 1:
            selected = devices[0][0]
        else:
            raise RuntimeError("Choose an input device in Setup.")
    if not any(i == selected for i, _ in devices):
        raise RuntimeError("The selected input device is unavailable.")
    info = sd.query_devices(selected, "input")
    for rate in (24000, int(round(info["default_samplerate"]))):
        try:
            sd.check_input_settings(device=selected, channels=1, dtype="int16", samplerate=rate)
            return selected, rate
        except Exception:
            continue
    raise RuntimeError("The input device does not support mono PCM at its available sample rates.")


class PCMResampler:
    """Stateful linear interpolation for mono signed 16-bit PCM."""
    def __init__(self, source_rate, target_rate):
        self.source_rate = source_rate
        self.target_rate = target_rate
        self.previous = None
        self.index = 0
        self.next_time = 0

    def process(self, data):
        if self.source_rate == self.target_rate:
            return data
        samples = array("h")
        samples.frombytes(data)
        result = array("h")
        for value in samples:
            if self.previous is None:
                result.append(value)
                self.previous = value
                self.next_time = self.source_rate
                continue
            self.index += 1
            upper = self.index * self.target_rate
            lower = upper - self.target_rate
            while self.next_time <= upper:
                fraction = (self.next_time - lower) / self.target_rate
                result.append(round(self.previous + (value - self.previous) * fraction))
                self.next_time += self.source_rate
            self.previous = value
        return result.tobytes()

