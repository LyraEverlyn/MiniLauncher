# roomguard

Ba bộ lọc launcher đặt vào bộ nhớ game khi bật các nút trong nhóm "Chống phá trong game". Không sửa file nào của game; tắt game là hết.

- `roomguard.c`: khối mã nhỏ đứng ở cùng một lệnh gọi với `loadguard`. Nó chỉ làm một việc: chạy `roomguard.lua` một lần trong Lua của game, rồi chuyển lời giữa script và launcher.
- `roomguard.lua`: các bộ lọc. Thay tối đa năm hàm Lua của game trong bộ nhớ.
- `build.sh`: tạo lại `MiniLauncher/Assets/roomguard.bin`. Cần `gcc-mingw-w64-i686`.
- `test.c`, `test.lua`: thử trên `liblua.dll` thật và script đã giải mã của game, trong một chương trình riêng, không đụng tới game. Các file đó là của game nên không có trong repo.

```
i686-w64-mingw32-gcc -O1 -o test.exe test.c
test.exe đường-dẫn\liblua.dll ..\..\MiniLauncher\Assets\roomguard.bin roomguard.lua test.lua - thư-mục-script-đã-giải-mã
```

Thay `-` bằng `..\..\MiniLauncher\Assets\loadguard.bin` để thử khi bật cả "Vá lỗ chạy mã".

## Lọc thế nào

| Nút | Hàm của game | Bỏ | Cho qua |
|---|---|---|---|
| Chặn lệnh phá phòng | `ScriptSupportTask.receiveTaskForHost`, `SandboxLuaMsg.Execute` | Mọi lệnh mà game thật không bao giờ gửi tới chủ phòng, gồm `HOST_BordCast` và các gói có thể giấu nó; `MULTI_MAP_TELEPORT_TOHOST`; đồ cửa hàng map (`DEVELOPERSTORE_EXTRASTOREITEM_TOHOST`) tặng cho người khác, hoặc quá 5 lần trong 10 giây | Sự kiện 1, 2, 10105, 10106, 10203; lệnh chủ phòng gửi cho người chơi |
| Chặn văng game, màn đen | `on` của dịch vụ tài khoản | `gm.kick`, `device_limit_kick`, `data.capture`, `punisher.*`, `report.log`, `sys.resetnick.update`, `gm` có Mini ID người gửi đứng đầu | Cùng các lệnh đó khi đến từ máy chủ (bắt đầu bằng bảng dữ liệu) |
| Chặn spam thông báo | `on` và `SandboxLuaMsg.Execute` | Tin đội không phải từ trưởng nhóm, gọi vào phòng không phải từ chủ phòng, bị kéo vào đội khi mình không xin, tin quá dài, tin quá nhiều trong 10 giây | Lời mời và thông báo bình thường |

Hàm thứ tư, `SocialHallDataMgr.ReqOrganizeTeam`, chỉ để ghi nhớ mình đã xin vào đội của ai.

Hàm thứ năm, `ScriptSupportTask.reportTaskToHost`, chỉ để ghi lại: nếu chính game này gửi đi một lệnh mà game thật không bao giờ gửi, nhật ký có dòng "Room guard trace: sent by this game" kèm đoạn mã đã gọi. Mỗi loại lệnh bị bỏ cũng được ghi một lần kèm nơi phát và một đoạn nội dung. "no Lua code" hay chỉ có `scriptsupporttask.lua` nghĩa là lệnh do engine đưa vào, thường là từ mạng.

## Giới hạn

- Cổng dịch chuyển sang map khác không dùng được với khách trong phòng của mình khi bật "Chặn lệnh phá phòng": tin này không ghi ai gửi nên không phân biệt được.
- Không chặn được chủ phòng phá khách, hay sự kiện giả qua lệnh 1 và 2.
- Đồ cửa hàng giả vẫn lọt nếu gửi thưa, vì bản quốc tế không kiểm tra mã đơn và lệnh mua thật có thể giống hệt. Mỗi món lọt qua đều được ghi vào nhật ký. Ghi được ai gửi hay không tùy engine có thêm `player_uin`, điều này chưa kiểm chứng.
- Dựa vào việc máy chủ luôn đặt Mini ID người gửi lên đầu. Script của game đều viết theo cách đó, nhưng chưa xem được phía máy chủ.

## Dấu vết để lại

Launcher không che giấu gì, nên anti-cheat của game có thể thấy: 4 byte bị đổi trong `loadstring` của `liblua.dll`; các vùng nhớ mới, trong đó có vùng chạy được không thuộc file nào; tối đa năm hàm Lua có nguồn là `MiniLauncher`; một bộ hẹn giờ trong `threadpool`; và launcher mở tiến trình game với quyền ghi bộ nhớ. Vì vậy có thể bị khoá acc.
