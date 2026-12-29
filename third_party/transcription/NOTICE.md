# Bundled transcription components

- [TinyASR and TinyLID source](https://github.com/dkaraush/tinyasr/tree/c2e03f26442ab2e4b9e14c3919a85eede2f86d84), Apache-2.0. See TinyASR-LICENSE.txt.
- [Telegram TinyASR model distribution](https://huggingface.co/TelegramMessenger/TinyASR/tree/0b8ad96c026b90e3d47e20fa2b3d7b0c87a68239), Apache-2.0. The source and model manifests pin the revisions and SHA-256 digests.
- FFmpeg executables are from the checksum-pinned imageio-ffmpeg 0.6.0 wheels, not from the machine's PATH. https://github.com/imageio/imageio-ffmpeg/tree/v0.6.0 ; the Python wrapper is not used at runtime. The included FFmpeg builds use GPL components; see GPL-3.txt, their `-version`/`-buildconf` output and upstream binary/build provenance at https://github.com/imageio/imageio-binaries/tree/master/ffmpeg . FFmpeg source releases: https://ffmpeg.org/releases/ . Preserve applicable license texts and corresponding source/build information when redistributing binaries.

The asset preparation tool also copies license files from the pinned decoder wheels. All these notices are embedded in the executable and extracted alongside its decoder on first transcription.
