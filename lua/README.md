# anti_rce.lua

Vá `safe_string2table` và `table_loadstring` của Mini World bằng một parser chỉ đọc dữ liệu, không bao giờ biên dịch chuỗi thành mã. File cũng gỡ `os.execute`, `io.popen`, `package.loadlib` và `ffi`.

**Trạng thái:** đã test trên Lua 5.1 và LuaJIT độc lập, chưa chạy trong game. MiniLauncher chưa nạp file này. Nó chỉ có tác dụng khi được nạp vào máy ảo Lua của game.

MiniLauncher bảo vệ bằng `GameGuard`, không phụ thuộc file này.

Chạy test từ thư mục gốc của repo:

```
lua5.1 lua/tests/run_tests.lua
```
