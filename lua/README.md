# anti_rce.lua

Vá lỗ hổng thực thi mã của Mini World trong máy ảo Lua của game. File gồm hai lớp:

1. **Parser chỉ đọc dữ liệu.** Thay `safe_string2table` và `table_loadstring` bằng một parser không bao giờ biên dịch chuỗi thành mã. Đây là hàm mà `ns_http.func.rpc` gọi trên nội dung HTTP trả về (xem mã dịch ngược `http.lua`, dòng ~590) và là đường tấn công gốc.

2. **Gỡ các hàm biên dịch và mở tiến trình.** Gỡ `loadstring`, `load`, `loadfile`, `dofile`, `os.execute`, `io.popen`, `package.loadlib` và `ffi`.

## Vì sao cần gỡ loadstring

Payload thật được tìm thấy không đi qua `safe_string2table`:

```lua
ns_http.func.rpc_string_raw('https://gist.githubusercontent.com/.../raw/', '', function(ret)
  loadstring(ret)()
end)
```

`rpc_string_raw` chỉ tải nội dung rồi đưa thẳng cho callback của kẻ tấn công, và callback tự gọi `loadstring(ret)()`. Vì vậy chỉ vá `safe_string2table` là **không đủ**; phải gỡ `loadstring`/`load` thì chuỗi tải từ gist mới không chạy được.

Nếu game thật sự cần `loadstring` ở chỗ hợp lệ và bị hỏng, đặt `_G.ANTI_RCE_ALLOW_LOADSTRING = true` **trước** khi nạp file này. Khi đó lớp parser vẫn chặn đường gốc, và GameGuard của launcher vẫn chặn việc mở chương trình ngoài.

## Trạng thái

Đã test trên Lua 5.1 và LuaJIT độc lập (xem bên dưới). **Chưa chạy trong game thật**, và MiniLauncher chưa nạp file này — vẫn cần tìm cách nạp vào máy ảo Lua của game. GameGuard bảo vệ không phụ thuộc file này.

## Giới hạn

- Không ngăn mã độc đã chạy đọc file hay gửi IP / thông tin thiết bị qua `MiniHttp.Get/Post` (đó là tính năng mạng hợp lệ của game).
- Chỉ có tác dụng nếu được nạp vào VM Lua trước khi game xử lý dữ liệu mạng.

## Chạy test

Từ thư mục gốc của repo:

```
lua5.1 lua/tests/run_tests.lua
luajit lua/tests/run_tests.lua
```
