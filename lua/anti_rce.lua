-- anti_rce.lua (Lua 5.1 / LuaJIT)
--
-- Vá safe_string2table và table_loadstring để dữ liệu nhận từ mạng không bao giờ
-- được biên dịch thành mã. Chuỗi được đọc bằng một parser dữ liệu thuần, hoàn toàn
-- không dùng loadstring, nên không cần danh sách từ khóa cấm.
--
-- File này phải được nạp bên trong máy ảo Lua của game, trước khi vào phòng.
-- Bản thân nó không tự chui vào game được; xem lua/README.md.

if rawget(_G, "AntiRce") then return end

local type, tonumber, pairs, error, pcall = type, tonumber, pairs, error, pcall
local find, sub, byte, char = string.find, string.sub, string.byte, string.char
local concat, floor = table.concat, math.floor

local MAX_LEN = 2 * 1024 * 1024
local MAX_DEPTH = 100

local blocked = 0

local ESCAPES = {
  a = "\a", b = "\b", f = "\f", n = "\n", r = "\r", t = "\t", v = "\v",
  ["\\"] = "\\", ['"'] = '"', ["'"] = "'", ["/"] = "/", ["\n"] = "\n",
}

local RESERVED = {}
for word in ([[and break do else elseif end false for function if in local nil not
  or repeat return then true until while]]):gmatch("%a+") do
  RESERVED[word] = true
end

local function utf8(cp)
  if cp < 0x80 then return char(cp) end
  if cp < 0x800 then return char(0xC0 + floor(cp / 0x40), 0x80 + cp % 0x40) end
  if cp < 0x10000 then
    return char(0xE0 + floor(cp / 0x1000), 0x80 + floor(cp / 0x40) % 0x40, 0x80 + cp % 0x40)
  end
  return char(0xF0 + floor(cp / 0x40000), 0x80 + floor(cp / 0x1000) % 0x40,
    0x80 + floor(cp / 0x40) % 0x40, 0x80 + cp % 0x40)
end

-- Bỏ qua khoảng trắng và chú thích, trả về vị trí ký tự có nghĩa tiếp theo.
local function skip(s, i)
  while true do
    i = find(s, "%S", i) or #s + 1
    if sub(s, i, i + 1) ~= "--" then return i end
    local _, open, eq = find(s, "^%[(=*)%[", i + 2)
    if open then
      local _, close = find(s, "]" .. eq .. "]", open + 1, true)
      if not close then error("unterminated comment") end
      i = close + 1
    else
      i = find(s, "\n", i, true) or #s + 1
    end
  end
end

local function readString(s, i)
  local quote = sub(s, i, i)
  local stop = quote == '"' and '["\\\n]' or "['\\\n]"
  local out, n = {}, 0
  i = i + 1
  while true do
    local j = find(s, stop, i)
    if not j then error("unterminated string") end
    n = n + 1
    out[n] = sub(s, i, j - 1)
    local c = sub(s, j, j)
    if c == quote then return concat(out), j + 1 end
    if c == "\n" then error("newline in string") end

    local e = sub(s, j + 1, j + 1)
    n = n + 1
    if ESCAPES[e] then
      out[n] = ESCAPES[e]
      i = j + 2
    elseif find(e, "%d") then
      local _, last, digits = find(s, "^(%d%d?%d?)", j + 1)
      local code = tonumber(digits)
      if code > 255 then error("bad escape") end
      out[n] = char(code)
      i = last + 1
    elseif e == "u" then
      local _, last, hex = find(s, "^(%x%x%x%x)", j + 2)
      if not hex then error("bad escape") end
      local cp = tonumber(hex, 16)
      if cp >= 0xD800 and cp < 0xDC00 then
        local _, last2, low = find(s, "^\\u([dD][c-fC-F]%x%x)", last + 1)
        if low then
          cp = 0x10000 + (cp - 0xD800) * 0x400 + (tonumber(low, 16) - 0xDC00)
          last = last2
        end
      end
      out[n] = utf8(cp)
      i = last + 1
    else
      error("bad escape")
    end
  end
end

local function readLongString(s, i)
  local _, open, eq = find(s, "^%[(=*)%[", i)
  local close, last = find(s, "]" .. eq .. "]", open + 1, true)
  if not close then error("unterminated string") end
  local first = open + 1
  if sub(s, first, first + 1) == "\r\n" then
    first = first + 2
  elseif sub(s, first, first) == "\n" then
    first = first + 1
  end
  return sub(s, first, close - 1), last + 1
end

local function readNumber(s, i)
  local _, last, text = find(s, "^(%-?%s*[%d%.][%w%.]*)", i)
  if not text then error("unexpected character") end
  -- Số mũ có dấu, ví dụ 1e-5 (không áp dụng cho số hex).
  if find(text, "[eE]$") and not find(text, "0[xX]") then
    local _, last2, exponent = find(s, "^([%+%-]%d+)", last + 1)
    if exponent then
      text = text .. exponent
      last = last2
    end
  end
  local negative = sub(text, 1, 1) == "-"
  local value = tonumber((text:gsub("^%-%s*", "")))
  if not value then error("bad number") end
  return negative and -value or value, last + 1
end

local readValue

-- Bảng Lua {...} hoặc object JSON {...}.
local function readTable(s, i, depth, json)
  local t, n = {}, 0
  i = skip(s, i + 1)
  while sub(s, i, i) ~= "}" do
    local c = sub(s, i, i)
    local key, value
    local _, wordEnd, word = find(s, "^([%a_][%w_]*)", i)
    local afterWord = word and skip(s, wordEnd + 1)

    if word and sub(s, afterWord, afterWord) == "=" then
      if RESERVED[word] then error("reserved word as key") end
      key = word
      i = skip(s, afterWord + 1)
    elseif c == "[" and not find(s, "^%[=*%[", i) then
      key, i = readValue(s, skip(s, i + 1), depth + 1, json)
      i = skip(s, i)
      if sub(s, i, i) ~= "]" then error("expected ]") end
      i = skip(s, i + 1)
      if sub(s, i, i) ~= "=" then error("expected =") end
      i = skip(s, i + 1)
      if key == nil or key ~= key then error("bad key") end
    elseif c == '"' then
      local text, after = readString(s, i)
      after = skip(s, after)
      if sub(s, after, after) == ":" then
        key = text
        i = skip(s, after + 1)
        json = true
      end
    end

    value, i = readValue(s, i, depth + 1, json)
    if key == nil then
      n = n + 1
      key = n
    end
    t[key] = value

    i = skip(s, i)
    c = sub(s, i, i)
    if c == "," or c == ";" then
      i = skip(s, i + 1)
    elseif c ~= "}" then
      error("expected , or }")
    end
  end
  return t, i + 1
end

local function readJsonArray(s, i, depth)
  local t, n = {}, 0
  i = skip(s, i + 1)
  while sub(s, i, i) ~= "]" do
    n = n + 1
    t[n], i = readValue(s, i, depth + 1, true)
    i = skip(s, i)
    local c = sub(s, i, i)
    if c == "," then
      i = skip(s, i + 1)
    elseif c ~= "]" then
      error("expected , or ]")
    end
  end
  return t, i + 1
end

function readValue(s, i, depth, json)
  if depth > MAX_DEPTH then error("nested too deeply") end
  local c = sub(s, i, i)
  if c == "{" then return readTable(s, i, depth, json) end
  if c == '"' or c == "'" then return readString(s, i) end
  if c == "[" then
    if json then return readJsonArray(s, i, depth) end
    if find(s, "^%[=*%[", i) then return readLongString(s, i) end
    error("unexpected [")
  end
  local _, last, word = find(s, "^([%a_][%w_]*)", i)
  if word then
    if word == "true" then return true, last + 1 end
    if word == "false" then return false, last + 1 end
    if word == "nil" or word == "null" then return nil, last + 1 end
    error("identifier is not data")
  end
  return readNumber(s, i)
end

local function parse(s)
  if #s > MAX_LEN then error("input too large") end
  local i = skip(s, 1)
  local c = sub(s, i, i)
  local value, after
  if c == "[" then
    value, after = readJsonArray(s, i, 1)
  elseif c == "{" then
    value, after = readTable(s, i, 1, false)
  else
    error("not a table")
  end
  if skip(s, after) <= #s then error("trailing data") end
  return value
end

-- Trả về bảng dữ liệu, hoặc nil nếu chuỗi chứa bất cứ thứ gì ngoài dữ liệu.
local function safeParse(s)
  local ok, value = pcall(parse, s)
  if ok then return value end
  blocked = blocked + 1
  return nil
end

-- Không lưu lại hàm gốc ở bất kỳ đâu: giữ tham chiếu là giữ nguyên lỗ hổng.
_G.safe_string2table = function(txt)
  if not txt then return end
  if type(txt) == "table" then return txt end
  if type(txt) ~= "string" then return {} end
  return safeParse(txt) or {}
end

_G.table_loadstring = function(txt)
  if type(txt) ~= "string" then return {} end
  return safeParse(txt) or {}
end

-- Gỡ các hàm mở tiến trình và nạp DLL, để mã chạy được bằng đường khác cũng
-- không mở được cmd.
local function denied()
  blocked = blocked + 1
  return nil, "blocked by AntiRce"
end

-- Chặn việc biên dịch chuỗi thành mã. Payload thật (xem lua/README.md) dùng chính
-- ns_http.func.rpc_string_raw(url, cb) roi goi loadstring(ret)() trong callback cua no,
-- KHONG di qua safe_string2table, nen phai go loadstring/load/loadfile/dofile thi moi chan duoc.
--
-- Cac ham nay bi go hoan toan. Neu game that su can dung chung o cho hop le va bi hong,
-- dat _G.ANTI_RCE_ALLOW_LOADSTRING = true TRUOC khi nap file nay de bo qua phan nay;
-- khi do foothold van bi chan boi safe_string2table, va GameGuard cua launcher van chan
-- viec mo chuong trinh ngoai.
if not rawget(_G, "ANTI_RCE_ALLOW_LOADSTRING") then
  for _, name in pairs({ "loadstring", "load", "loadfile", "dofile" }) do
    if rawget(_G, name) ~= nil then _G[name] = denied end
  end
end

local TARGETS = { os = { "execute" }, io = { "popen" }, package = { "loadlib" } }
for lib, names in pairs(TARGETS) do
  local t = rawget(_G, lib)
  if type(t) == "table" then
    for _, name in pairs(names) do
      if t[name] ~= nil then t[name] = denied end
    end
  end
end

-- LuaJIT: ffi gọi được thẳng WinAPI.
if type(package) == "table" then
  if type(package.loaded) == "table" then package.loaded.ffi = nil end
  if type(package.preload) == "table" then package.preload.ffi = denied end
end

_G.AntiRce = {
  parse = safeParse,
  getBlockedCount = function() return blocked end,
}
