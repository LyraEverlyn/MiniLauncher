# Kiem chung guard tren may that

`attack_sim.py` gia lam game bi RCE va thu mo calc, notepad, cmd va mot `.exe` vo hai tha vao thu muc. `GuardSelfTest` chay no ben trong dung lop `GameGuard` cua launcher va in ra nhung gi bi chan.

`attack_sim.py` vo hai: no chi mo app he thong (tu dong dong sau 2 giay), khong gui gi di, khong sua/xoa file cua ban.

## Chay

Can [Python](https://www.python.org/downloads/) va .NET 10 SDK.

```
dotnet run --project tools\GuardSelfTest -- C:\Windows\py.exe tools\attack_sim.py
```

(Neu khong co `py.exe`, thay bang duong dan toi `python.exe`.)

Them `--strict` ngay sau `--` de thu che do Strict guard:

```
dotnet run --project tools\GuardSelfTest -- --strict C:\Windows\py.exe tools\attack_sim.py
```

## Doc ket qua

- Moi lan mo app can co mot dong `BLOCKED ...`, va cuoi cung la danh sach cac chuong trinh bi chan.
- Neu thay dong `VAN DANG CHAY (guard khong chan)` thi cho do khong bi chan - bao lai cho minh.
- O che do mac dinh, mot lenh rat ngan co the kip chay xong truoc khi bi tat; `BLOCKED` van hien vi guard tat no ngay sau do. Che do `--strict` chan ngay tu dau.

So sanh: chay thang `py tools\attack_sim.py` (khong qua guard) thi calc/notepad se that su mo ra - do la luc khong duoc bao ve.

## Kiem tuong lua (FirewallSelfTest)

Dung mot ban sao cua `curl.exe` dong vai game, bat tuong lua that (hien 1 hop UAC), kiem tra rang chi "game" bi chan, chuong trinh khac khong bi anh huong, va tat di la het chan. Khong dung toi game that.

```
dotnet run --project tools\FirewallSelfTest -- MiniLauncher\bin\Release\net10.0-windows\MiniLauncher.exe
```

## Kiem luat doc file (ReadFenceSelfTest)

Dung luat "Chi doc file Mini World" len cac thu muc that tren may, thu doc bang dung quyen cua game, in ra ket qua roi go luat. Khong mo game. Chay bang quyen administrator, luc game da dong.

```
dotnet run --project tools\ReadFenceSelfTest -c Release
```
