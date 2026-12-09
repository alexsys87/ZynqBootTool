#!/usr/bin/env bash
# Regenerates the reference images used by the tests. Needs: arm-none-eabi and aarch64-linux-gnu binutils,
# dtc and mkimage (device-tree-compiler, u-boot-tools), openssl,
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
aarch64-linux-gnu-ld -z max-page-size=0x1000 -Ttext=0x10000000 -e 0x10000010 $W/a64.o -o zynqmp/app64.elf
arm-none-eabi-as $W/pmu.s -o $W/pmu.o && arm-none-eabi-ld -z max-page-size=0x1000 -Ttext=0xffdc0000 $W/pmu.o -o zynqmp/pmufw.elf
arm-none-eabi-ld -z max-page-size=0x1000 -Ttext=0x10 $W/fsbl.o -o zynqmp/fsbl32.elf

python3 - <<'P'
import struct, random
random.seed(7)
rnd = lambda n: bytes(random.getrandbits(8) for _ in range(n))
def payload(idcode):
    # dummy words, bus width detection, sync word, NOP, write IDCODE, then random "configuration data"
    return (bytes([0xff]*32) + bytes.fromhex("000000bb11220044ffffffffffffffffaa995566" "20000000" "30018001")
            + struct.pack(">I", idcode) + rnd(1000))
def sec(k, s): s = s.encode() + b'\0'; return k.encode() + struct.pack(">H", len(s)) + s
def bit(part, idcode):
    data = payload(idcode)
    h = bytes.fromhex("00090ff00ff00ff00ff0000001") + sec('a', "top;UserID=0XFFFFFFFF") + sec('b', part) + sec('c', "2026/12/07") + sec('d', "12:00:00")
    return h + b'e' + struct.pack(">I", len(data)) + data
open("zynq/system.bit", "wb").write(bit("7z020clg400", 0x13727093))
open("zynqmp/zu.bit", "wb").write(bit("xczu9egffvb", 0x24738093))
open("zynq/data.bin", "wb").write(rnd(1001))
open("zynqmp/data.bin", "wb").write(rnd(1001))
open("zynq/kernel.bin", "wb").write(rnd(3000))
P

# Device trees (with labels and __symbols__), a FIT with a kernel and that DTB, a legacy uImage.
dtc -q -@ -p 256 -I dts -O dtb -o zynq/system.dtb zynq/system.dts
dtc -q -@ -p 256 -I dts -O dtb -o zynqmp/system.dtb zynqmp/system.dts
export SOURCE_DATE_EPOCH=1796601600
(cd zynq && mkimage -q -f image.its image.ub)
mkimage -q -A arm64 -O linux -T kernel -C none -a 0x200000 -e 0x200000 -n "Test kernel" -d zynq/kernel.bin zynqmp/kernel.uimg

(cd zynq && $BOOTGEN -arch zynq -image boot.bif -o expected.bin -w on >/dev/null && $MKBOOTIMAGE mkbootimage.bif mkbootimage.bin >/dev/null)
(cd zynq_multi && $BOOTGEN -arch zynq -image boot.bif -o expected.bin -w on >/dev/null)
(cd zynqmp && $BOOTGEN -arch zynqmp -image boot.bif -o expected.bin -w on >/dev/null && $BOOTGEN -arch zynqmp -image attrs.bif -o attrs.bin -w on >/dev/null && $MKBOOTIMAGE -u mkbootimage.bif mkbootimage.bin >/dev/null)
# bootgen -process_bitstream bin: bitstreams as the FPGA manager loads them
(cd zynq && printf 'all:\n{\n system.bit\n}\n' > $W/z.bif && cp system.bit $W/ && (cd $W && $BOOTGEN -arch zynq -image z.bif -process_bitstream bin -w on >/dev/null) && cp $W/system.bit.bin .)
(cd zynqmp && printf 'all:\n{\n [destination_device=pl] zu.bit\n}\n' > $W/zm.bif && cp zu.bit $W/ && (cd $W && $BOOTGEN -arch zynqmp -image zm.bif -process_bitstream bin -w on >/dev/null) && cp $W/zu.bit.bin .)
# Checksums and RSA authentication; the PPK hashes as bootgen prints them for the eFuses.
# secure/keys holds TEST keys only (made once with openssl genrsa, kept so that signed images are reproducible).
(cd secure && mkdir -p keys && for k in psk2048 ssk2048; do [ -f keys/$k.pem ] || openssl genrsa -out keys/$k.pem 2048 2>/dev/null; done \
  && for k in psk4096 ssk4096; do [ -f keys/$k.pem ] || openssl genrsa -out keys/$k.pem 4096 2>/dev/null; done \
  && $BOOTGEN -arch zynq -image zynq_md5.bif -o zynq_md5.bin -w on >/dev/null \
  && $BOOTGEN -arch zynq -image zynq_auth.bif -o zynq_auth.bin -w on -efuseppkbits zynq_ppk.txt >/dev/null \
  && $BOOTGEN -arch zynqmp -image zynqmp_sha3.bif -o zynqmp_sha3.bin -w on >/dev/null \
  && $BOOTGEN -arch zynqmp -image zynqmp_auth.bif -o zynqmp_auth.bin -w on -efuseppkbits zynqmp_ppk.txt >/dev/null \
  && $BOOTGEN -arch zynq -image zynq_enc.bif -o zynq_enc.bin -w on -p xc7z020 >/dev/null \
  && $BOOTGEN -arch zynqmp -image zynqmp_enc.bif -o zynqmp_enc.bin -w on -p xczu9eg >/dev/null)
# (secure/aes holds TEST AES key files; bootgen creates missing ones with random keys.)
rm -rf $W
echo done
