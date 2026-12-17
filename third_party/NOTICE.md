# STools Licensing & Source Attribution

## STools & Pinned SinE Interconnect Component

- **STools** and the pinned Windows interconnect native binary (`third_party/slink/slink_native.dll`, built from the SinE `SLink-Core` interconnect kernel, Copyright (c) 2026 SinE) are governed by the root `LICENSE` (**STools Source-Available License**).
- The pinned payload checksum, upstream revision, and full Rust dependency license notices are tracked under `third_party/slink/`.

## Historical Source Provenance

- STools desktop suite, search engine, AI quick search, translation engine, and SinE visual grammar are developed and maintained by SinE; earlier internal prototypes (including legacy WPF / WinUI front ends) are not distributed.

## Third-Party Components & Licenses

All third-party open-source components, fonts, data, and redistributable runtimes remain under their own original licenses. Full license texts and notices are bundled in `third_party/licenses/`:

- **SinE Sans (`SinESansCommon-VF.otf`)**: SIL Open Font License 1.1 — `licenses/SinE-Sans-OFL-1.1.txt`.
- **SinE-Icons**: MIT License — `licenses/SinE-Icons-MIT.txt`.
- **SinE-Tokens**: MIT License — `licenses/SinE-Tokens-MIT.txt`.
- **Pinyin data (`mozillazg/pinyin-data`, commit `9193766130af24d2ac54230be979b2e98ac66223`)**: MIT License — `licenses/SSearch-THIRD_PARTY_NOTICES.txt`.
- **Inno Setup Simplified Chinese translation** (Zhenghan Yang / Kira, https://github.com/kira-96/Inno-Setup-Chinese-Simplified-Translation): MIT License — `licenses/InnoSetup-ChineseSimplified-MIT.txt` (used to build the installation wizard).
- **STranslation provenance license**: MIT License — `licenses/STranslation-LICENSE`.
- **Optional offline high-precision OCR (`STools-OCR-PPv5-win-x64.zip`)**: `ONNX Runtime 1.22.0` (MIT) and `PaddleOCR PP-OCRv5 Mobile` / `RapidOCR v3.10.0` ONNX conversion (Apache-2.0) — `licenses/STranslation-THIRD-PARTY-NOTICES.txt` and `licenses/Apache-2.0.txt`. Automatically provisioned on first launch (when online) or imported manually from the offline archive, verified by SHA-256, and shared across SinE applications under `%LOCALAPPDATA%\SinE\Shared\Ocr\PP-OCRv5`. Built-in Windows OCR (`Windows.Media.Ocr`) is provided by the OS.
- **Rust dependencies linked into `slink_native.dll`** (61 permissive crates: MIT / Apache-2.0 / BSD-2-Clause / BSD-3-Clause / Unlicense / Unicode-3.0; zero copyleft crates): `slink/Rust-THIRD-PARTY-NOTICES.txt` (bundled into releases as `third_party/licenses/Rust-THIRD-PARTY-NOTICES.txt`, generated from the pinned `SLink-Core` Cargo lockfile by `tools/Build-Interconnect.ps1`).

The desktop host and index worker are compiled to native x64 machine code via .NET 10 NativeAOT with zero third-party NuGet dependencies in production code.
