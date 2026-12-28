# ATAK in VRAM Saver

Compression in VRAM Saver is based on **ATAK (Anomaly Texture Analysis Kit)** by **mrchocolate**,
<https://github.com/noisethanks/atak>. Used **with the author's permission**.
The credit and the link are in the program under Settings and must also be in the readme and
the post.

- `bin/texconv.exe`: the encoder ATAK ships, unchanged (copied from https://github.com/expand0501/texmerge, which names the
  source commit): Texconv-Custom-DLL by matyalatte, <https://github.com/matyalatte/Texconv-Custom-DLL>, with
  Microsoft DirectXTex.
- From ATAK's default profiles: the list of textures that must not be compressed (`noCompress` in `src\Core.cs`), and the
  rule that X-Ray bump maps become BC7, never BC5 (all four channels are used).
- `licenses/`: license texts of the encoder, shown in the program.
