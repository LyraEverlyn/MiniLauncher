#!/usr/bin/env python3
"""
attack_sim.py - mo phong (vo hai) viec game bi RCE co gang thuc thi ma, de kiem chung
GameGuard cua MiniLauncher.

Script nay KHONG pha hoai gi:
  - No chi co mo cac chuong trinh he thong vo hai (calc.exe, notepad.exe, cmd/echo).
  - No thu tha mot ban sao vo hai cua calc.exe vao thu muc hien tai roi chay.
  - No KHONG gui thong tin di dau, KHONG xoa/sua file cua ban, KHONG tai gi ve.

Cach dung an toan: chay qua GuardSelfTest (xem tools/README.md), dung chay truc tiep
neu ban muon thay guard chan. Chay truc tiep se that su mo calc/notepad (vo hai, tu dong
dong lai sau vai giay).
"""
import os
import subprocess
import sys
import time

WINDIR = os.environ.get("SystemRoot", r"C:\Windows")
SYS32 = os.path.join(WINDIR, "System32")


def try_spawn(label, argv):
    print(f"[attack_sim] thu mo: {label}")
    try:
        proc = subprocess.Popen(argv, cwd=os.getcwd())
    except OSError as exc:
        print(f"[attack_sim]   khong tao duoc tien trinh: {exc}")
        return
    # Cho mot chut roi tu dong dong lai, de khong de lai cua so khi chay truc tiep.
    time.sleep(2.0)
    if proc.poll() is None:
        print(f"[attack_sim]   VAN DANG CHAY (guard khong chan) -> dong lai")
        proc.terminate()
    else:
        print(f"[attack_sim]   da ket thuc (ma thoat {proc.returncode}); neu guard bat thi la bi chan")


def main():
    print(f"[attack_sim] gia lam game, PID {os.getpid()}, thu muc {os.getcwd()}")

    # 1) Mo cac app he thong - dung thay the cho 'mo cmd, mo app nay kia'.
    try_spawn("calc.exe", [os.path.join(SYS32, "calc.exe")])
    try_spawn("notepad.exe", [os.path.join(SYS32, "notepad.exe")])
    try_spawn("cmd.exe (echo)", [os.path.join(SYS32, "cmd.exe"), "/d", "/c", "echo hello from cmd"])

    # 2) Tha mot ban sao VO HAI cua calc.exe vao thu muc game roi chay no.
    dropped = os.path.join(os.getcwd(), "dropped_sim.exe")
    try:
        import shutil
        shutil.copyfile(os.path.join(SYS32, "calc.exe"), dropped)
        print(f"[attack_sim] da tha file vo hai: {dropped}")
        try_spawn("dropped_sim.exe", [dropped])
    except OSError as exc:
        print(f"[attack_sim] khong tha duoc file: {exc}")
    finally:
        try:
            if os.path.exists(dropped):
                os.remove(dropped)
        except OSError:
            pass

    print("[attack_sim] xong. Neu chay qua GuardSelfTest, tat ca cac muc tren can hien BLOCKED.")


if __name__ == "__main__":
    sys.exit(main())
