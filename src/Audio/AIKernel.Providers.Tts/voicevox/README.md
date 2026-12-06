# VOICEVOX 互換のローカル音声合成

AIKernel.Providers.Tts 0.4.0 のローカル候補です。音響モデルとボコーダを含む公式の `0.vvm` を VOICEVOX Core 0.16.x の C API から直接ロードします。Open JTalk が読みとアクセントを推定し、CPU で PCM WAV を合成します。

初期プロファイルの対象は「ずんだもん・ノーマル」（スタイル 3）です。クレジットは **VOICEVOX:ずんだもん** です。利用前に音声ごとの条件を確認してください。パッケージに音声モデル、辞書、ランタイムは同梱しません。[VOICEVOX 利用規約](https://voicevox.hiroshiba.jp/term/)・[ずんだもんの利用条件](https://zunko.jp/con_ongen_kiyaku.html)・[公式 VVM](https://github.com/VOICEVOX/voicevox_vvm/releases/tag/0.16.2)

## ローカル起動

Python 3 と同じリリース候補の Monolith `StandardModels` ディレクトリを用意し、`PYTHONPATH` にその絶対パスを設定してください。辞書、CPU 用 ONNX Runtime、VOICEVOX Core は運用者が信頼するインストール先を指定します。設定領域は運用者が管理し、モデルと同じボリュームに置きます。

```powershell
$runtime = $env:VOICEVOX_RUNTIME_DIR
$registry = $env:AIKERNEL_CONFIG_ROOT
$voice = @("--config-root", $registry, "--core", "$runtime/voicevox_core.dll",
           "--onnxruntime", "$runtime/voicevox_onnxruntime.dll", "--dictionary", "$runtime/open_jtalk_dic_utf_8-1.11")
python voicevox_runtime.py verify @voice --snapshot $env:VOICEVOX_MODEL_DIR
python voicevox_runtime.py approve @voice
python voicevox_runtime.py serve @voice --port 50121
```

`verify` はファイルのサイズと公式 SHA-256 を検査します。`approve` は運用者の操作です。検証済みファイルを開いて音声を合成する試験に成功すると、有効化の記録を作成します。`serve` は起動時に再照合し、各要求で承認の継続を確認します。`revoke` で承認を取り消せます。

## 契約

- Studio 等のクライアントは `GET /speakers` の名前からスタイルを選び、`POST /audio_query`、必要に応じて `/mora_pitch` または `/mora_data`、最後に `/synthesis` を呼びます。`/accent_phrases` と `/mora_length` も利用できます。表示用の文字列を保持したまま、読み用の文字列を `text` で送れます。
- 運用者の `--user-dictionary` には VOICEVOX 形式のユーザー辞書 JSON を指定します。起動時に Open JTalk に適用されます。合成で使った辞書の SHA-256 は SDK の実行結果にも記録されます。
- .NET の `TtsProvider` には `TtsSettings` の `Endpoint` にループバック URL（末尾にスラッシュ）、`Engine = "voicevox-core"`、`Voice = "zundamon-normal"`、`Language = "ja"` を指定します。CPU 並列度は起動時の `--threads` で設定できます。
- 対応入力は1要求512文字までです。外部クライアント向けの認証サーバーとしての運用は対象外です。
