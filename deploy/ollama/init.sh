#!/bin/sh
# Builds the ops console's model (ADR-0006) on the ollama service: pulls the pinned base model, refuses it if
# its manifest digest isn't the one recorded here, then creates auction-operator from the Modelfile.
# Safe to repeat: a pulled model and an unchanged Modelfile make both steps quick.
set -eu
base=qwen3:4b-instruct-2507-q4_K_M
# The first 12 hex digits of the manifest digest sha256:0edcdef34593eac1… (resolved 2026-12-03), as `ollama list` shows it.
expected_id=0edcdef34593

ollama pull "$base"
if ! ollama list | grep -q "^$base[[:space:]]*$expected_id"; then
    echo "The pulled $base is not the pinned build ($expected_id); update deploy/ollama after checking it." >&2
    exit 1
fi
ollama create auction-operator -f /modelfile/Modelfile
