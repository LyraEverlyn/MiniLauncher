# loadguard

Khối mã nhỏ launcher đặt vào bộ nhớ game khi bật "Vá lỗ chạy mã". Nó đứng giữa `loadstring` và `luaL_loadbuffer` trong `liblua.dll`, chỉ cho chữ do người chơi khác gửi đi qua nếu đó là dữ liệu thuần.

- `loadguard.c`: bộ lọc.
- `build.sh`: tạo lại `MiniLauncher/Assets/loadguard.bin`. Cần `gcc-mingw-w64-i686`.

Địa chỉ trong `LoadGuard.cs` chỉ đúng cho một bản `liblua.dll` (kiểm bằng SHA-256). Bản khác thì launcher không sửa gì và báo là chưa bảo vệ.
