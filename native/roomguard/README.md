# roomguard

Ba bộ lọc launcher đặt vào bộ nhớ game khi bật các nút trong nhóm "Chống phá trong game". Không sửa file nào của game; tắt game là hết.

- `roomguard.c`: khối mã nhỏ đứng ở cùng một lệnh gọi với `loadguard`. Nó chỉ làm một việc: chạy `roomguard.lua` một lần trong Lua của game, rồi chuyển lời giữa script và launcher.
- `roomguard.lua`: các bộ lọc. Thay tối đa năm hàm Lua của game trong bộ nhớ.
- `sendercheck.c`: khối mã nhỏ ghi lại kết nối thật của người gửi, xem mục "Tự kick".
- `build.sh`: tạo lại `roomguard.bin` và `sendercheck.bin` trong `MiniLauncher/Assets`. Cần `gcc-mingw-w64-i686`.
- `test.c`, `test.lua`: thử trên `liblua.dll` thật và script đã giải mã của game, trong một chương trình riêng, không đụng tới game. Các file đó là của game nên không có trong repo.

```
i686-w64-mingw32-gcc -O1 -o test.exe test.c
test.exe đường-dẫn\liblua.dll ..\..\MiniLauncher\Assets\roomguard.bin roomguard.lua test.lua - thư-mục-script-đã-giải-mã ..\..\MiniLauncher\Assets\sendercheck.bin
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

## Tự kick người phá liên tục

Nút riêng, mặc định tắt, cần bật "Chặn lệnh phá phòng". Khi đang làm chủ phòng, ai có ít nhất N lệnh bị bỏ trong 10 giây (N là 10, 20, 50 hoặc 100; mặc định 20), rải trên ít nhất 3 giây khác nhau, thì bị mời ra bằng đúng hai lệnh mà nút kick và danh sách đen của game dùng:

1. `AccountManager:sendToClientKickInfo(0, uin)`: báo cho người đó là chủ phòng mời ra.
2. Khoảng một giây sau, `AccountManager:requestRoomKickPlayer(uin)`: ngắt kết nối của họ.

Chỉ đếm người gửi mà engine đưa vào `receiveTaskForHost`, không đếm ID ghi trong nội dung tin. Không bao giờ kick chính mình, người không có trong phòng, hay khi đang làm khách hoặc ở phòng thuê. Việc kick chạy trong bộ hẹn giờ mỗi giây, không chạy giữa lúc đang nhận tin.

**ID người gửi giả được**, nên phải so với kết nối. Đọc mã `libSandBoxEngine.dll` (2026-12-28): máy gửi tự ghi Mini ID của mình vào 4 byte ngay sau byte đầu gói tin (`UDPConnection::send`), máy chủ phòng đọc lại đúng 4 byte đó (`UDPConnection::onProcessMsg`) và không so với kết nối thật.

`sendercheck.c` đứng trước `onProcessMsg`, chỉ ghi lại rồi chuyển nguyên gói tin cho game: gói mang ID nào, và RakNet nhận nó từ kết nối nào (kết nối được đặt tên theo Mini ID). Khi có lệnh bị bỏ, script hỏi `origin(ID)`:

- Khớp: tính cho đúng người đó.
- ID đó đang bị một kết nối khác dùng: tính cho kết nối kia, kể cả khi nó mạo danh chính chủ phòng.
- Không rõ, hoặc kết nối không phải người trong phòng (ví dụ phòng đi qua máy chuyển tiếp của game): không kick ai, chỉ ghi nhật ký.

Khối này chỉ có mặt khi bật nút tự kick; tắt nút thì lệnh gọi gốc được trả lại. Khác phiên bản `libSandBoxEngine.dll` thì không vá và không kick ai.

## Giới hạn

- Cổng dịch chuyển sang map khác không dùng được với khách trong phòng của mình khi bật "Chặn lệnh phá phòng": tin này không ghi ai gửi nên không phân biệt được.
- Không chặn được chủ phòng phá khách, hay sự kiện giả qua lệnh 1 và 2.
- Đồ cửa hàng giả vẫn lọt nếu gửi thưa, vì bản quốc tế không kiểm tra mã đơn và lệnh mua thật có thể giống hệt. Mỗi món lọt qua đều được ghi vào nhật ký. Ghi được ai gửi hay không tùy engine có thêm `player_uin`, điều này chưa kiểm chứng.
- Mini ID trong các dòng "from Mini ID" của lệnh phá phòng là ID người gửi tự khai; khi bật tự kick, nhật ký ghi thêm ID thật nếu hai bên khác nhau.
- Dựa vào việc máy chủ luôn đặt Mini ID người gửi lên đầu. Script của game đều viết theo cách đó, nhưng chưa xem được phía máy chủ.

## Dấu vết để lại

Launcher không che giấu gì, nên anti-cheat của game có thể thấy: 4 byte bị đổi trong `loadstring` của `liblua.dll`; khi bật tự kick, thêm 4 byte trong `libSandBoxEngine.dll`; các vùng nhớ mới, trong đó có vùng chạy được không thuộc file nào; tối đa năm hàm Lua có nguồn là `MiniLauncher`; một bộ hẹn giờ trong `threadpool`; và launcher mở tiến trình game với quyền ghi bộ nhớ. Vì vậy có thể bị khoá acc.
