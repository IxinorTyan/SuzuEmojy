# Windows 和 Android 共用的缩放核心

输入同一份编码文件和相同的最长边（1–720 px），只对超限图片调用。两端都从源文件解码，不传入平台解码后的位图。静态图和单帧 GIF 输出 PNG；多帧 GIF 合成完整画面后逐帧缩小，保留时长和循环设置。沿用图库 v1 去重规则：静态图用直通 RGBA 像素，动图用完整 GIF 文件。源画面上限 1600 万像素，GIF 缩放后累计上限 96 × 1024² 像素。

正常构建直接使用仓库里的库文件。修改算法或依赖时，从本目录用 PowerShell 同时重建三个目标。以下为 Rust 1.99.1、NDK r27c，两个仓库在同级目录；将 `ANDROID_NDK_HOME` 指向 NDK 根目录，使用纯英文临时路径。

```powershell
rustup toolchain install 1.99.1-x86_64-pc-windows-gnu
rustup target add --toolchain 1.99.1-x86_64-pc-windows-gnu aarch64-linux-android x86_64-linux-android
$out = Join-Path $env:TEMP 'suzu-resize'
$bin = Join-Path $env:ANDROID_NDK_HOME 'toolchains/llvm/prebuilt/windows-x86_64/bin'
$android = '../../../SuzuEmojy_Android/app/src'
cargo +1.99.1-x86_64-pc-windows-gnu rustc --locked --release --target-dir $out -- -C opt-level=s -C lto=fat
if ($LASTEXITCODE) { throw 'Windows build failed' }
Copy-Item "$out/release/suzu_resize.dll" .
foreach ($arch in 'aarch64','x86_64') {
    $triple = "$arch-linux-android"
    $dest = if ($arch -eq 'aarch64') { 'resize/jniLibs/arm64-v8a' } else { 'resizeTest/jniLibs/x86_64' }
    Set-Item "Env:CARGO_TARGET_$($arch.ToUpperInvariant())_LINUX_ANDROID_LINKER" "$bin/${triple}26-clang.cmd"
    cargo +1.99.1-x86_64-pc-windows-gnu rustc --locked --release --target-dir $out --target $triple -- -C link-arg=-Wl,-z,max-page-size=16384
    if ($LASTEXITCODE) { throw "$triple build failed" }
    Copy-Item "$out/$triple/release/libsuzu_resize.so" "$android/$dest/"
}
Copy-Item LICENSE.TXT "$android/main/assets/licenses/suzu-resize/"
```

正式 APK 只带 ARM64；x86_64 用于隔离的模拟器测试。改依赖时同步检查第三方授权。两端共用测试输入和预期哈希，见 Windows 的 `win_frontend_tests/resize-fixtures` 和 Android 的 `app/src/androidTest/assets/resize-fixtures`。重建后分别运行 Windows 的 `--library-refurbish-tests` 和 Android 的 `EdgeAuditTest`。
