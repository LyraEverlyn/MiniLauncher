# loadguard

Khối mã nhỏ launcher đặt vào bộ nhớ game khi bật "Vá lỗ chạy mã". Nó đứng giữa `loadstring` và `luaL_loadbuffer` trong `liblua.dll`, chỉ cho chữ do người chơi khác gửi đi qua nếu đó là dữ liệu thuần.

- `loadguard.c`: bộ lọc.
- `build.sh`: tạo lại `MiniLauncher/Assets/loadguard.bin`. Cần `gcc-mingw-w64-i686`.
- `test.c`: thử `loadguard.bin` trên `liblua.dll` thật, trong một chương trình riêng, không đụng tới game. File `liblua.dll` là của game nên không có trong repo.

```
i686-w64-mingw32-gcc -O1 -o test.exe test.c
test.exe đường-dẫn\liblua.dll ..\..\MiniLauncher\Assets\loadguard.bin [các file dữ liệu để so sánh]
```

Địa chỉ trong `LoadGuard.cs` chỉ đúng cho một bản `liblua.dll` (kiểm bằng SHA-256). Bản khác thì launcher không sửa gì và báo là chưa bảo vệ.
