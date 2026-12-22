-- Chạy từ thư mục gốc của repo: lua5.1 lua/tests/run_tests.lua
local passed, failed = 0, 0
local function check(name, ok)
  if ok then passed = passed + 1 else failed = failed + 1; print("FAIL  " .. name) end
end

local HIT = false
function pwn() HIT = true; return "" end

-- Bản có lỗ hổng, để chứng minh payload trong test thật sự nguy hiểm.
local function vulnerable(txt)
  local f = loadstring("return " .. txt)
  return f and f()
end
safe_string2table = vulnerable
table_loadstring = vulnerable

pcall(safe_string2table, "{pwn()}")
check("baseline: payload runs without the patch", HIT)

local bytecode = string.dump(function() pwn() end)
-- The patch neutralizes loadstring, so capture the real one for building expected values below.
local realLoadstring = loadstring
dofile("lua/anti_rce.lua")

local function same(a, b)
  if type(a) ~= type(b) then return false end
  if type(a) ~= "table" then return a == b end
  for k, v in pairs(a) do if not same(v, b[k]) then return false end end
  for k in pairs(b) do if a[k] == nil then return false end end
  return true
end

local attacks = {
  "pwn()", "{pwn()}", "{a=pwn()}", '{a=pwn""}', "{a=pwn{}}", "{[pwn()]=1}", "{pwn}",
  "(function() pwn() return {} end)()", "{(function() pwn() end)()}",
  "{} , pwn()", "{} pwn()", "{}; pwn()", "{} or pwn()", "{a=1 .. pwn()}", "{a=-pwn()}",
  "{a=[[ ]] .. pwn() .. [[ ]]}", "{--[[x]]pwn()}", "{--x\npwn()}",
  "{a=1--[[\n]],b=pwn()}", '{"a":pwn()}', '{"a":[pwn()]}', "[pwn()]",
  '{("x"):rep(1e9)}', "{(function() while true do end end)()}",
  "{a=os.execute('calc')}", "{a=_G.pwn()}", bytecode, "{" .. bytecode .. "}",
  ("{"):rep(1e5), ("{"):rep(1e5) .. ("}"):rep(1e5), "{a=", "{'", "{[[", "", " ", "{a=1", "{1 2}",
}
for _, fn in ipairs({ "safe_string2table", "table_loadstring" }) do
  for i, payload in ipairs(attacks) do
    HIT = false
    local ok, result = pcall(_G[fn], payload)
    local name = fn .. " attack #" .. i .. " " .. payload:sub(1, 40):gsub("%c", "?")
    check(name .. " (executed)", not HIT)
    check(name .. " (returns empty table)", ok and same(result, {}))
  end
end

-- Dữ liệu hợp lệ phải ra đúng như loadstring.
local legit = {
  "{}", "{1,2,3}", "{1;2;}", "{a=1,b='x',c=\"y\"}", "{[1]={true,-2.5},['k']=false}",
  "{os='win',io=1,debug=true,_G=2}", "{['end']=1}", "{url='http://a.b/c?(d):e'}",
  "{a=1, -- note\n b=2}", "{a=--[[x]]1}", "{0x1F, 1e3, 1e-3, .5, 5., - 3}",
  "{a='\\65\\n\\t\\\\\\''}", "{a=[[line]] , b=[==[ ]] ]==]}", "{a=[[\nfirst newline]]}",
  "{1,nil,3}", "{a={b={c={d={}}}}}", " \n{ a = 1 , } ", "{[ [[k]] ]=1}", "{[-1]=2,[1.5]=3}",
  "{a='\\' , b=pwn() , c='}", "{\"a\",\"b\"}", "{'Xin ch\195\160o'}",
}
for _, text in ipairs(legit) do
  local expected = assert(realLoadstring("return " .. text))()
  check("legit " .. text:gsub("%c", "?"), same(safe_string2table(text), expected))
end

check("json object", same(safe_string2table('{"a":1,"b":[1,[2,3]],"c":{"d":null,"e":true}}'),
  { a = 1, b = { 1, { 2, 3 } }, c = { e = true } }))
check("json nested array", same(safe_string2table("[[1,2],[3]]"), { { 1, 2 }, { 3 } }))
check("json escapes", same(safe_string2table('{"a":"\\u00e0\\/\\ud83d\\ude00"}'),
  { a = "\195\160/\240\159\152\128" }))
check("nil input", safe_string2table(nil) == nil)
check("table input is passed through", same(safe_string2table({ 1 }), { 1 }))

check("os.execute removed", os.execute("exit 0") == nil)
check("io.popen removed", io.popen("echo x") == nil)
check("package.loadlib removed", package.loadlib("x", "y") == nil)
for k, v in pairs(_G) do check("original not reachable via _G." .. tostring(k), v ~= vulnerable) end

-- The real payload: ns_http.func.rpc_string_raw(url, callback) hands the raw HTTP body to the
-- attacker's own callback, which does loadstring(ret)(). This never touches safe_string2table, so
-- loadstring/load/loadfile/dofile must be neutralized for it to fail.
check("loadstring removed", loadstring("return 1") == nil)
check("load removed", load(function() return "return 1" end) == nil)
check("loadfile removed", loadfile("/etc/hostname") == nil)
check("dofile removed", dofile("/etc/hostname") == nil)

do
  HIT = false
  -- The callback exactly as in the screenshot; onUrlCallBack delivers the body as the first arg.
  local attacker_callback = function(ret) local f = loadstring(ret); if f then f() end end
  local gist_body = "pwn()"
  -- rpc_string_raw does not compile anything itself; its callback does. pcall around the whole
  -- thing because, with loadstring gone, loadstring(ret) returns nil and calling it would error.
  pcall(attacker_callback, gist_body)
  check("gist -> loadstring payload does not execute", not HIT)
end

local big = "{" .. ("1,"):rep(2 ^ 20 - 5) .. "}"
local started = os.clock()
check("2 MB table parses", #safe_string2table(big) == 2 ^ 20 - 5)
check("2 MB table under 3 s", os.clock() - started < 3)
check("over 2 MB rejected", same(safe_string2table(big .. (" "):rep(100)), {}))

print(("%d passed, %d failed"):format(passed, failed))
os.exit(failed == 0 and 0 or 1)
