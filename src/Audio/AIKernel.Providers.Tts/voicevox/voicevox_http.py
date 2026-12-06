"""Studio's VOICEVOX talk routes and the existing AIKernel TTS HTTP transport."""
import json
import math
import re
from http.server import BaseHTTPRequestHandler, HTTPServer
from urllib.parse import parse_qs, urlsplit

STYLE = 3
ALIAS = "zundamon-normal"
VOICE = "ずんだもん"
ENGINE = "voicevox-core"
SDK_MODEL = "voicevox-0-zundamon-normal"
MODEL = "VOICEVOX/0-zundamon-normal"
REVISION = "0.16.2"
MAX_TEXT = 512
MAX_BODY = 256 * 1024


def number(value, low, high):
    if type(value) not in (float, int) or not math.isfinite(value) or not low <= value <= high:
        raise ValueError("numeric value out of range")
    return value


def bounded_text(value):
    if not isinstance(value, str) or not value.strip() or len(value) > MAX_TEXT or "\x00" in value:
        raise ValueError("invalid reading text")
    return value


def valid_phrases(phrases):
    if not isinstance(phrases, list) or not 1 <= len(phrases) <= MAX_TEXT:
        raise ValueError("invalid accent phrases")
    count, seconds = 0, 0.0
    for phrase in phrases:
        moras = phrase["moras"]
        if not isinstance(moras, list) or not moras or type(phrase["accent"]) is not int or not 1 <= phrase["accent"] <= len(moras):
            raise ValueError("invalid accent")
        for mora in [*moras, *([phrase["pause_mora"]] if phrase.get("pause_mora") else [])]:
            count += 1
            if count > 2 * MAX_TEXT:
                raise ValueError("too many moras")
            seconds += number(mora["vowel_length"], 0, 5)
            if mora.get("consonant_length") is not None:
                seconds += number(mora["consonant_length"], 0, 5)
            number(mora["pitch"], 0, 16)
    return seconds


def validate_audio(query):
    seconds = valid_phrases(query["accent_phrases"])
    speed = number(query["speedScale"], 0.5, 2)
    seconds += number(query["prePhonemeLength"], 0, 5) + number(query["postPhonemeLength"], 0, 5)
    number(query["pitchScale"], -0.15, 0.15)
    number(query["intonationScale"], 0, 2)
    number(query["volumeScale"], 0, 2)
    if (type(query["outputSamplingRate"]) is not int or not 8000 <= query["outputSamplingRate"] <= 48000
            or type(query["outputStereo"]) is not bool or seconds / speed > 65):
        raise ValueError("audio output exceeds limit")


def as_bool(value):
    if value not in ("true", "false"):
        raise ValueError("expected true or false")
    return value == "true"


def read_body(handler):
    lengths = handler.headers.get_all("Content-Length", [])
    transfer = handler.headers.get_all("Transfer-Encoding", [])
    if transfer:
        if lengths or len(transfer) != 1 or transfer[0].lower() != "chunked":
            raise ValueError("ambiguous request framing")
        data = bytearray()
        while True:
            header = handler.rfile.readline(80)
            if not header.endswith(b"\r\n") or not re.fullmatch(rb"[0-9a-fA-F]{1,8}", header[:-2]):
                raise ValueError("invalid chunk")
            size = int(header[:-2], 16)
            if size > MAX_BODY - len(data):
                raise OverflowError("body too large")
            if size:
                chunk = handler.rfile.read(size)
                if len(chunk) != size:
                    raise ValueError("incomplete body")
                data.extend(chunk)
            if handler.rfile.read(2) != b"\r\n":
                raise ValueError("invalid chunk terminator")
            if not size:
                return data
    if len(lengths) > 1:
        raise ValueError("ambiguous length")
    length = int(lengths[0]) if lengths else 0
    if not 0 <= length <= MAX_BODY:
        raise OverflowError("body too large")
    data = handler.rfile.read(length)
    if len(data) != length:
        raise ValueError("incomplete body")
    return data


def prepare_pauses(query):
    length, factor = query.pop("pauseLength", None), number(query.pop("pauseLengthScale", 1), 0, 5)
    if length is not None:
        number(length, 0, 5)
    for phrase in query["accent_phrases"]:
        pause = phrase.get("pause_mora")
        if pause is not None:
            pause["vowel_length"] = (pause["vowel_length"] if length is None else length) * factor


def serve(core, port, check_active, dictionary_revision):
    allowed = []
    for speaker in core.speakers:
        styles = [s for s in speaker["styles"] if s["id"] == STYLE and s["name"] == "ノーマル"]
        if styles and speaker["name"] == VOICE:
            allowed.append({**speaker, "styles": styles})
    if len(allowed) != 1:
        raise ValueError("approved voice missing from model")

    class Handler(BaseHTTPRequestHandler):
        def setup(self):
            super().setup()
            self.connection.settimeout(10)

        def log_message(self, *args):
            pass  # The query string can contain private reading text.

        def reply(self, status, value, headers=None):
            wav = isinstance(value, bytes)
            body = value if wav else json.dumps(value, ensure_ascii=False, allow_nan=False).encode()
            self.send_response(status)
            self.send_header("Content-Type", "audio/wav" if wav else "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            for key, val in (headers or {}).items():
                self.send_header(key, val)
            self.end_headers()
            self.wfile.write(body)

        def handle_request(self):
            authority = self.headers.get("Host", "")
            if authority not in (f"127.0.0.1:{port}", f"localhost:{port}") or self.headers.get("Origin") not in (None, "http://" + authority):
                return self.reply(403, {"detail":"loopback clients only"})
            if not check_active():
                return self.reply(403, {"detail":"approval is no longer active"})
            try:
                path = urlsplit(self.path)
                args = parse_qs(path.query, strict_parsing=True, keep_blank_values=True, max_num_fields=12)
                if any(len(v) != 1 for v in args.values()):
                    raise ValueError("duplicate parameter")
                params = {k:v[0] for k,v in args.items()}
                if self.command == "GET":
                    if path.path == "/speakers":
                        return self.reply(200, allowed)
                    if path.path == "/version":
                        return self.reply(200, core.version)
                    if path.path == "/health":
                        return self.reply(200, {"engine": ENGINE, "languages": ["ja"], "voices": [ALIAS],
                                                "features": ["model_id", "model_revision", "fallback_policy", *(["dictionary_revision"] if dictionary_revision else [])]})
                    return self.reply(404, {"detail":"unknown route"})
                if path.path not in ("/audio_query","/accent_phrases","/mora_data","/mora_pitch","/mora_length","/synthesis","/synthesize"):
                    return self.reply(404, {"detail":"unknown route"})
                data = read_body(self)
                body = json.loads(data) if data else None
                if path.path == "/synthesize":
                    if body["voice"] != ALIAS:
                        return self.reply(422, {"detail":"unknown voice"}, {"X-Tts-Error":"unsupported_voice"})
                    if body["language"] != "ja":
                        return self.reply(422, {"detail":"unsupported language"}, {"X-Tts-Error":"unsupported_language"})
                    for field, expected in (("model_id",SDK_MODEL), ("model_revision",REVISION), ("dictionary_revision",dictionary_revision)):
                        if body.get(field) is not None and body[field] != expected:
                            raise ValueError("unsupported selection")
                    if any(body.get(k) is not None for k in ("preset_id","preset_revision")) or body.get("fallback_policy") not in (None,"allow","forbid"):
                        raise ValueError("unsupported selection")
                    query = core.analyze("create_audio_query", bounded_text(body["text"]), STYLE)
                    query["speedScale"] = number(body["speed"], 0.5, 2)
                    validate_audio(query)
                    headers = {"X-Tts-Engine": ENGINE, "X-Tts-Voice": ALIAS, "X-Tts-Model-Id": SDK_MODEL,
                               "X-Tts-Model-Revision": REVISION, "X-Tts-Used-Fallback": "false"}
                    if dictionary_revision:
                        headers["X-Tts-Dictionary-Revision"] = dictionary_revision
                    return self.reply(200, core.render(query, STYLE, True), headers)
                if params.get("speaker") not in (str(STYLE), VOICE, VOICE+"（ノーマル）", ALIAS):
                    return self.reply(422, {"detail":"unregistered style"})
                if path.path in ("/audio_query", "/accent_phrases"):
                    operation = "create" + path.path.replace("/", "_")
                    if as_bool(params.get("is_kana","false")):
                        operation += "_from_kana"
                    result = core.analyze(operation, bounded_text(params["text"]), STYLE)
                    if path.path == "/audio_query":
                        result.update(pauseLength=None, pauseLengthScale=1.0)
                    return self.reply(200, result)
                if path.path == "/synthesis":
                    prepare_pauses(body)
                    validate_audio(body)
                    return self.reply(200, core.render(body, STYLE, as_bool(params.get("enable_interrogative_upspeak","true"))))
                valid_phrases(body)
                op = {"/mora_data":"replace_mora_data","/mora_length":"replace_phoneme_length","/mora_pitch":"replace_mora_pitch"}
                return self.reply(200, core.analyze(op[path.path], body, STYLE))
            except OverflowError:
                return self.reply(413, {"detail":"input too large"})
            except (ValueError, KeyError, TypeError, AttributeError, UnicodeError):
                return self.reply(422, {"detail":"invalid input or unsupported synthesis parameters"})

        do_GET = do_POST = handle_request

    with HTTPServer(("127.0.0.1", port), Handler) as server:
        server.serve_forever()
