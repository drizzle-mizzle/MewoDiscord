#!/bin/sh
set -eu

whisper=https://huggingface.co/sandrohanea/whisper.net/resolve/3172f1d6a8051229081aeb628e7021e0ee6217a3
yamnet=https://huggingface.co/zeropointnine/yamnet-onnx/resolve/ac2ca3bd45d12ec1f19f1144205ea529b4e9dedf
mkdir -p "$1"
cd "$1"

fetch() {
    name=$(basename "$1")
    if ! echo "$2  $name" | sha256sum -c --status; then
        curl -fsSL --retry 3 "$1" -o "$name.part"
        echo "$2  $name.part" | sha256sum -c -
        mv "$name.part" "$name"
    fi
}

fetch "$whisper/vad/ggml-silero-v6.2.0.bin" 2aa269b785eeb53a82983a20501ddf7c1d9c48e33ab63a41391ac6c9f7fb6987
fetch "$whisper/classic/ggml-base.bin" 60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe
fetch "$yamnet/yamnet_class_map.csv" cdf24d193e196d9e95912a2667051ae203e92a2ba09449218ccb40ef787c6df2
fetch "$yamnet/yamnet.onnx" 1510041dce24a2e9e84ec546807ac408ae496da6d1ed41bc3ccba649623f8e19
