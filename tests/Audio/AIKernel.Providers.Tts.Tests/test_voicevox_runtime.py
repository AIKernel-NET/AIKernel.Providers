from pathlib import Path
import io
import unittest
from email.message import Message
import sys
sys.path.insert(0, str(Path(__file__).resolve().parents[3]/"src"/"Audio"/"AIKernel.Providers.Tts"/"voicevox"))
from voicevox_http import read_body, prepare_pauses, MAX_BODY

class Framing(unittest.TestCase):
    def body(self, headers, blob):
        class Request: pass
        req = Request()
        req.headers = Message()
        for k,v in headers: req.headers[k] = v
        req.rfile = io.BytesIO(blob)
        return read_body(req)

    def test_dotnet_chunked_json(self):
        self.assertEqual(self.body([("Transfer-Encoding","chunked")], b"1\r\n[\r\n1\r\n]\r\n0\r\n\r\n"), b"[]")

    def test_conflicting_framing(self):
        with self.assertRaises(ValueError):
            self.body([("Transfer-Encoding","chunked"),("Content-Length","7")], b"")

    def test_limit_before_allocation(self):
        with self.assertRaises(OverflowError):
            self.body([("Transfer-Encoding","chunked")], f"{MAX_BODY+1:x}\r\n".encode())

    def test_adjusted_pause(self):
        query={"pauseLength":0.25,"pauseLengthScale":2,"accent_phrases":[{"pause_mora":{"vowel_length":0.12}}]}
        prepare_pauses(query)
        self.assertEqual(query["accent_phrases"][0]["pause_mora"]["vowel_length"],0.5)

if __name__ == "__main__":
    unittest.main()
