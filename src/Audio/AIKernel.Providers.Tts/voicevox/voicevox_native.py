"""Direct CPU binding to the VOICEVOX Core 0.16 C API. No engine process is used."""
import ctypes as C
import json
import os
from contextlib import ExitStack
from pathlib import Path

P = C.c_void_p
OUT = C.POINTER(P)
STR = C.c_char_p
STYLE = C.c_uint32


class LoadOptions(C.Structure):
    _fields_ = [("filename", STR)]


class InitializeOptions(C.Structure):
    _fields_ = [("acceleration_mode", C.c_int32), ("cpu_num_threads", C.c_uint16)]


class SynthesisOptions(C.Structure):
    _fields_ = [("enable_interrogative_upspeak", C.c_bool)]


class VoicevoxCore(ExitStack):
    """Owns native resources in reverse creation order; one caller at a time."""

    def __init__(self, library, onnx, dictionary, model, threads, user_dictionary=None):
        super().__init__()
        try:
            library, onnx, dictionary, model = (Path(p).resolve(strict=True) for p in (library, onnx, dictionary, model))
            if not 1 <= threads <= 64:
                raise ValueError("threads must be between 1 and 64")
            if os.name == "nt":
                self.enter_context(os.add_dll_directory(str(library.parent)))
            self.lib = C.CDLL(str(library))
            self.version = self.bind("get_version", STR)().decode()
            if not self.version.startswith("0.16."):
                raise ValueError("This binding requires VOICEVOX Core 0.16.x")
            self.message = self.bind("error_result_to_message", STR, C.c_int32)
            self.free_json = self.bind("json_free", None, P)
            self.free_wave = self.bind("wav_free", None, P)
            ort = P()
            self.checked("onnxruntime_load_once", (LoadOptions, OUT), LoadOptions(str(onnx).encode()), C.byref(ort))
            jtalk = self.handle("open_jtalk_rc", "new", (STR,), (str(dictionary).encode(),))
            if user_dictionary:
                user = self.bind("user_dict_new", P)()
                self.callback(self.bind("user_dict_delete", None, P), user)
                self.checked("user_dict_load", (P, STR), user, str(Path(user_dictionary).resolve(strict=True)).encode())
                self.checked("open_jtalk_rc_use_user_dict", (P, P), jtalk, user)
            self.synth = self.handle("synthesizer", "new", (P, P, InitializeOptions), (ort, jtalk, InitializeOptions(1, threads)))
            if self.bind("synthesizer_is_gpu_mode", C.c_bool, P)(self.synth):
                raise RuntimeError("CPU placement was required")
            vvm = self.handle("voice_model_file", "open", (STR,), (str(model).encode(),))
            self.checked("synthesizer_load_voice_model", (P, P), self.synth, vvm)
            metas = self.bind("synthesizer_create_metas_json", P, P)(self.synth)
            self.speakers = self.take_json(metas)
        except BaseException:
            self.close()
            raise

    def bind(self, name, result, *args):
        fn = getattr(self.lib, "voicevox_" + name)
        fn.argtypes, fn.restype = args, result
        return fn

    def checked(self, name, types, *args):
        code = self.bind(name, C.c_int32, *types)(*args)
        if code:
            raise ValueError(self.message(code).decode("utf-8"))

    def handle(self, family, action, types, args):
        target = P()
        self.checked(family + "_" + action, (*types, OUT), *args, C.byref(target))
        self.callback(self.bind(family + "_delete", None, P), target)
        return target

    def take_json(self, ptr):
        if not ptr:
            raise RuntimeError("No native JSON result")
        try:
            return json.loads(C.string_at(ptr))
        finally:
            self.free_json(ptr)

    def analyze(self, operation, value, style):
        data = value if isinstance(value, str) else json.dumps(value, ensure_ascii=False, allow_nan=False)
        result = P()
        self.checked("synthesizer_" + operation, (P, STR, STYLE, OUT), self.synth, data.encode(), style, C.byref(result))
        return self.take_json(result)

    def render(self, query, style, upspeak):
        data, length = P(), C.c_size_t()
        self.checked("synthesizer_synthesis", (P, STR, STYLE, SynthesisOptions, C.POINTER(C.c_size_t), OUT),
                     self.synth, json.dumps(query, allow_nan=False).encode(), style,
                     SynthesisOptions(upspeak), C.byref(length), C.byref(data))
        try:
            return C.string_at(data, length.value)
        finally:
            self.free_wave(data)
