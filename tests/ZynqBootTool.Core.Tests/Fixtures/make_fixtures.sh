#!/usr/bin/env bash
# Regenerates the reference images used by the tests. Needs: arm-none-eabi and aarch64-linux-gnu binutils,
# Xilinx bootgen (github.com/Xilinx/bootgen) and zynq-mkbootimage (github.com/antmicro/zynq-mkbootimage).
#   BOOTGEN=/path/bootgen MKBOOTIMAGE=/path/mkbootimage ./make_fixtures.sh
set -euo pipefail
cd "$(dirname "$0")"
BOOTGEN=${BOOTGEN:-bootgen}
MKBOOTIMAGE=${MKBOOTIMAGE:-mkbootimage}
W=$(mktemp -d)

cat > $W/fsbl.s <<'S'
.text
.global _start
_start: b _start
.rept 300
.word 0x12345678
.endr
.data
.word 0xdeadbeef, 0xcafebabe
.asciz "hello fsbl"
S
cat > $W/uboot.s <<'S'
.text
.global _start
_start: b _start
.rept 500
.word 0x11223344
.endr
.section .rodata
.asciz "u-boot test"
.bss
.space 4096
S
cat > $W/a64.s <<'S'
.text
.global _start
_start: b _start
.rept 400
.word 0x55667788
.endr
.data
.quad 0x1122334455667788
S
cat > $W/pmu.s <<'S'
.text
.global _start
_start: .rept 200
.word 0xa0b0c0d0
.endr
S
arm-none-eabi-as $W/fsbl.s -o $W/fsbl.o && arm-none-eabi-ld -z max-page-size=0x1000 -Ttext=0x0 -Tdata=0x2000 $W/fsbl.o -o zynq/fsbl.elf
arm-none-eabi-as $W/uboot.s -o $W/uboot.o && arm-none-eabi-ld -z max-page-size=0x1000 -Ttext=0x04000000 $W/uboot.o -o zynq/u-boot.elf
cp zynq/fsbl.elf zynq_multi/fsbl.elf; cp zynq/u-boot.elf zynq_multi/u-boot.elf
aarch64-linux-gnu-as $W/a64.s -o $W/a64.o
aarch64-linux-gnu-ld -z max-page-size=0x1000 -Ttext=0xfffc0000 -Tdata=0xfffd0000 $W/a64.o -o zynqmp/fsbl_a53.elf
aarch64-linux-gnu-ld -z max-page-size=0x1000 -Ttext=0x08000000 $W/a64.o -o zynqmp/bl31.elf
aarch64-linux-gnu-ld -z max-page-size=0x1000 -Ttext=0x08000000 -e 0x08000010 $W/a64.o -o zynqmp/app64.elf
arm-none-eabi-as $W/pmu.s -o $W/pmu.o && arm-none-eabi-ld -z max-page-size=0x1000 -Ttext=0xffdc0000 $W/pmu.o -o zynqmp/pmufw.elf
arm-none-eabi-ld -z max-page-size=0x1000 -Ttext=0x10 $W/fsbl.o -o zynqmp/fsbl32.elf

python3 - <<'P'
import struct, random
random.seed(7)
rnd = lambda n: bytes(random.getrandbits(8) for _ in range(n))
payload = bytes([0xff]*32) + bytes.fromhex("000000bb11220044ffffffffffffffffaa995566") + rnd(1000)
def sec(k, s): s = s.encode() + b'\0'; return k.encode() + struct.pack(">H", len(s)) + s
def bit(part):
    h = bytes.fromhex("00090ff00ff00ff00ff0000001") + sec('a', "top;UserID=0XFFFFFFFF") + sec('b', part) + sec('c', "2026/12/07") + sec('d', "12:00:00")
    return h + b'e' + struct.pack(">I", len(payload)) + payload
open("zynq/system.bit", "wb").write(bit("7z020clg400"))
open("zynqmp/zu.bit", "wb").write(bit("xczu9egffvb"))
open("zynq/data.bin", "wb").write(rnd(1001))
open("zynqmp/data.bin", "wb").write(rnd(1001))
open("zynq/system.dtb", "wb").write(bytes.fromhex("d00dfeed") + rnd(300))
open("zynqmp/system.dtb", "wb").write(bytes.fromhex("d00dfeed") + rnd(300))
P

(cd zynq && $BOOTGEN -arch zynq -image boot.bif -o expected.bin -w on >/dev/null && $MKBOOTIMAGE mkbootimage.bif mkbootimage.bin >/dev/null)
(cd zynq_multi && $BOOTGEN -arch zynq -image boot.bif -o expected.bin -w on >/dev/null)
(cd zynqmp && $BOOTGEN -arch zynqmp -image boot.bif -o expected.bin -w on >/dev/null && $BOOTGEN -arch zynqmp -image attrs.bif -o attrs.bin -w on >/dev/null && $MKBOOTIMAGE -u mkbootimage.bif mkbootimage.bin >/dev/null)
rm -rf $W
echo done
