#!/usr/bin/env bash
# Smoke test of a published zynqboottool-cli executable (trimmed single file): the main commands once,
# results compared with the reference images made by bootgen (tests/ZynqBootTool.Core.Tests/Fixtures).
#   tests/cli-smoke.sh path/to/zynqboottool-cli
set -euo pipefail
CLI=$(cd "$(dirname "$1")" && pwd)/$(basename "$1")
DATA=$(cd "$(dirname "$0")/ZynqBootTool.Core.Tests/Fixtures" && pwd)
W=$(mktemp -d)
trap 'rm -rf "$W"' EXIT
cd "$W"
step() { echo "== $*"; }

"$CLI" --version

step "bootgen syntax: same bytes as bootgen"
"$CLI" -arch zynq -image "$DATA/zynq/boot.bif" -o zynq.bin -w on
cmp zynq.bin "$DATA/zynq/expected.bin"
"$CLI" -arch zynqmp -image "$DATA/zynqmp/boot.bif" -o i zynqmp.bin -w on
cmp zynqmp.bin "$DATA/zynqmp/expected.bin"
"$CLI" -read zynqmp.bin | grep -q "PARTITION HEADERS"

step "process_bitstream"
cp "$DATA/zynq/system.bit" .
printf 'all:\n{\n system.bit\n}\n' > bit.bif
"$CLI" -arch zynq -image bit.bif -process_bitstream bin
cmp system.bit.bin "$DATA/zynq/system.bit.bin"

step "info, list, check"
"$CLI" info zynq.bin | grep -q "FIT: Test FIT"
"$CLI" list zynqmp.bin | grep -q "kernel.uimg"
"$CLI" check zynqmp.bin
if "$CLI" check --strict "$DATA/zynqmp/attrs.bin" > /dev/null; then echo "check --strict should fail"; exit 1; fi

step "unpack and rebuild"
"$CLI" unpack zynqmp.bin -o unpacked
"$CLI" build unpacked/boot.bif --arch zynqmp -o rebuilt.bin
cmp rebuilt.bin zynqmp.bin

step "device tree: decompile, compile back, bootargs"
"$CLI" dts zynq.bin --list
"$CLI" dts zynq.bin -p system.dtb -o sys.dts
"$CLI" dtb zynq.bin -p system.dtb -i sys.dts -o same.bin
cmp same.bin zynq.bin
"$CLI" bootargs zynq.bin --set "console=ttyPS0,115200 root=/dev/sda1" -o args.bin
test "$("$CLI" bootargs args.bin | grep -c 'root=/dev/sda1')" = 2

step "extract, replace"
"$CLI" extract zynqmp.bin --pmu -o pmu.elf
"$CLI" replace zynqmp.bin --pmu -i pmu.elf -o pmu.bin
cmp pmu.bin zynqmp.bin

step "compare"
"$CLI" compare zynq.bin same.bin --exit-code
if "$CLI" compare zynq.bin args.bin --exit-code > compare.txt; then echo "compare should report the change"; exit 1; fi
grep -q "changed  system.dtb" compare.txt
"$CLI" compare zynq.bin args.bin -p image.ub | grep -q "^+.*root=/dev/sda1"

step "verify checksums and signatures"
"$CLI" verify "$DATA/secure/zynqmp_auth.bin" --require --ppk-hash "$(tr -d '\r\n' < "$DATA/secure/zynqmp_ppk.txt")"
"$CLI" verify "$DATA/secure/zynq_auth.bin" --require
"$CLI" verify "$DATA/secure/zynqmp_sha3.bin" --require
if "$CLI" verify zynq.bin --require > /dev/null; then echo "verify --require should fail without signatures"; exit 1; fi

step "secure images: build like bootgen, sign again"
for n in zynq_md5:zynq zynq_auth:zynq zynq_enc:zynq zynqmp_sha3:zynqmp zynqmp_auth:zynqmp zynqmp_enc:zynqmp; do
  f=${n%%:*}; a=${n##*:}
  "$CLI" -arch "$a" -image "$DATA/secure/$f.bif" -o "sec_$f.bin" -w on > /dev/null
  cmp "sec_$f.bin" "$DATA/secure/$f.bin"
done
"$CLI" sign "$DATA/secure/zynqmp_auth.bin" --psk "$DATA/secure/keys/psk4096.pem" --ssk "$DATA/secure/keys/ssk4096.pem" --spk-id 1 -p 0,1,2,4 -o resigned.bin > /dev/null
cmp resigned.bin "$DATA/secure/zynqmp_auth.bin"

echo "cli smoke test passed"
