-- Run by test.c. Loads the game's own scripts (threadpool, class, room messages, room tasks, account events) with small
-- stand-ins for the parts written in C++, then plays both sides: what the game itself sends must arrive, what the
-- cheat menus send must not.
local passed, failures = 0, 0
local function check(ok, what)
    if ok then passed = passed + 1 else failures = failures + 1 io.write("FAIL: ", what, "\n") end
end
local real_print, now = print, 1000000
print = function() end
os.time = function(t) return t and 0 or now end

local function script(path)
    local file = assert(io.open(GAME .. "/" .. path, "rb"))
    local text = file:read("*a")
    file:close()
    return text
end
-- Through load, not loadstring: only loadstring goes through the guard.
local function run(path, text)
    text = text or script(path)
    local done
    local chunk = assert(load(function() if not done then done = true return text end end, "@" .. path))
    return chunk()
end

-- Stand-ins ------------------------------------------------------------------------------------------------------
local nothing = function() end
local client = { isPC = function() return true end, GetAppId = function() return 410 end, isPureServer = function() return false end }
GetClientInfo = function() return client end
GetIWorldConfig = function() return { getGameData = function() return 10 end } end
MiniLog, MiniLogWarning, Log, ShowGameTips = nothing, nothing, nothing, nothing
loadwwwcache = function() return {} end
ErrorCode = { OK = 0, TIMEOUT = 1000, FAILED = 1, NOT_IN_THREAD = 1006 }

-- Just enough JSON: messages here are Lua tables, passed by name.
local boxes = {}
local function box(value) boxes[#boxes + 1] = value return "#" .. #boxes end
local function unbox(text) return boxes[tonumber(text:match("^#(%d+)"))] end
package.loaded.cjson = { decode = unbox, encode = box }

run("commonresource/script/luascript/threadpool.lua")
check(loadstring("return 1")() == 1 and started() == 0, "the script waits until the thread pool runs")
threadpool:setLogger(nil)
threadpool:init(now * 1000, 20)

run("commonresource/script/ui/mobile/classex.lua")
class = run("commonresource/script/luascript/class.lua") or class

-- Room messages: the game's real SandboxLuaMsg.
SandboxClass = {}
function SandboxClass:Class(name)
    local c = {}
    c.__index = c
    function c:new() local o = setmetatable({}, c) o:constructor() return o end
    SandboxClass[name] = c
    return c
end
run("commonresource/script/sandboxengine/sandboxengine/sandboxcore/netmsg/sandboxluanetmgs.lua")
run("commonresource/script/sandboxengine/sandboxengine/sandboxcore/netmsg/sandboxluanetmsgname.lua")

-- Room tasks: the game's real ScriptSupportTask, with a recording stand-in for the services it calls.
local called = {}
local service = setmetatable({}, { __index = function(_, method) return function() called[#called + 1] = method end end })
GameVmSeversList = setmetatable({}, { __index = function() return service end })
GameVM = { Task = { receive = function(_, name) called[#called + 1] = "task " .. name end } }
ScriptSupport_TriggerEvent = function(name) called[#called + 1] = "event " .. name end
ScriptSupportCtrl = { jsonToTable = function(_, text) return unbox(text:match("#%d+")) end }
run("commonresource/script/luascript/ugc/scriptsupport/scriptsupporttask.lua")

-- Account events: the game's real on/listento, cut out of the service class.
local service_text = script("script/luascript/clientex/serviceatclientside.lua")
local first, last = service_text:find("  on = function(self, eid, ...)", 1, true), service_text:find("  online = function(self", 1, true)
local listen, listen_end = service_text:find("  listento = function(self, eid, func)", 1, true), service_text:find("  info = function(self, cb)", 1, true)
run("service", "Service = {\n" .. service_text:sub(first, last - 1) .. service_text:sub(listen, listen_end - 1) .. "}")
local function new_service() return setmetatable({ listeners = {} }, { __index = Service }) end
AccountManager = setmetatable({ origin = {} }, { __index = function(_, k) return k == "service" and account_service or nil end })
account_service = new_service()

-- The team and friend classes, on the game's real Class/GetInst.
local leader, host = 1000000111, 1000000222
local Team = Class("TeamupService")
function Team:GetInst() return self end
function Team:IsLeader(uin) return uin == leader end
local Hall = Class("SocialHallDataMgr")
local hall_requests = 0
function Hall:ReqOrganizeTeam() hall_requests = hall_requests + 1 end
ClientCurGame = { getHostUin = function() return host end }

local got = {}
local function listen_to(service, name) service:listento(name, function(...) got[#got + 1] = { name, ... } end) end
local EVENTS = {
    "gm.kick", "device_limit_kick", "data.capture", "punisher.warning", "punisher.mute", "report.log", "sys.resetnick.update",
    "gm", "teamservice.notifyMember", "InviteJoinRoom", "SocialHallDataMgr.organize_team_resp", "SocialHallDataMgr.organize_team_req",
    "FriendTraceMgr.trace_confirm_req", "gamesettle.give_a_like", "data.update", "mail.update", "chat_query", "recharge.pc",
    "mapbag.update", "buddy", "team", "TeamVocieManage.TeamVocieOption",
}
for _, name in ipairs(EVENTS) do listen_to(account_service, name) end

-- Time ------------------------------------------------------------------------------------------------------------
-- The block looks at the real clock, so wait for it; the script looks at the game's.
local clock = os.clock
local function settle() local t = clock() while clock() - t < 1.3 do end loadstring("return 1")() end
local function pass(seconds) for _ = 1, seconds do now = now + 1 threadpool:update(now * 1000) end end

local function event(...)
    got = {}
    -- The way the network code calls it: by name, on the object.
    account_service["on"](account_service, ...)
    return #got == 1
end
local function room(name, content)
    local ran = 0
    local handle = SandboxLuaMsg:SubscibeMsgHandle(name, function() ran = ran + 1 end)
    SandboxLuaMsg:Execute(handle, content or box({}))
    SandboxLuaMsg.pool[handle] = nil
    return ran == 1
end
local function task(id, data, text)
    called = {}
    SSTaskReceiveForHost(1000000333, id, (text or "") .. box(data))
    return #called > 0
end
local bomb = { "world", "spawnProjectile", { 1, 2, 3 } }
local BOMB = '["world","spawnProjectile",[1,2,3]]'

-- Before: every attack works, so the checks below mean something -----------------------------------------------------
check(task(5, bomb), "unguarded: a bomb command runs")
check(event("gm.kick", 1000000333, 0), "unguarded: a forged kick arrives")
check(room("MULTI_MAP_TELEPORT_TOHOST"), "unguarded: a teleport command runs")
local ITEM = "DEVELOPERSTORE_EXTRASTOREITEM_TOHOST"
local function item(to, sender) return box({ role_id = to, itemid = 15056, itemnum = 999, player_uin = sender }) end
local free = 0
for _ = 1, 50 do if room(ITEM, item(1000000333)) then free = free + 1 end end
check(free == 50, "unguarded: every forged item arrives")

settle()
check(started() == 1, "the script starts once the game is ready")
local log = events()
for _, name in ipairs({ "events", "tasks", "messages", "requests" }) do check(log:find("ready\t" .. name .. "\t", 1, true), name .. " is in place") end

-- 1. Commands to the host -----------------------------------------------------------------------------------------
check(not task(5, bomb, BOMB), "a bomb command is refused")
local bomb_log = events()
check(bomb_log:find("command\tworld.spawnProjectile\t1000000333\t1\n", 1, true), "the refusal names the command and the sender")
check(bomb_log:find("trace\treceived world.spawnProjectile, by scriptsupporttask.lua:%d+ < test.lua:%d+[^\n]*, data %[\"world\"[^\n]*\t1000000333\t1\n"), "and where it came from: " .. bomb_log)
task(5, bomb, BOMB)
check(not events():find("trace", 1, true), "but only once")
local network = coroutine.wrap(SSTaskReceiveForHost)
network(1000000333, 5, '["chat","sendChat",["hi"]]')
check(events():find("trace\treceived chat.sendChat, by scriptsupporttask.lua:%d+, data "), "one from the network has only the receiving function")
local crossed
WorldMgr = { syncSSTaskToHost = function(_, id) crossed = id return true end }
ScriptSupportCtrl.tableToJson = ScriptSupportCtrl.tableToJson or function(_, t) return box(t) end
check(ScriptSupportTask:reportTaskToHost(5, { "chat", "sendChat", { "la la\tla" } }) and crossed == 5, "a command leaving this game is not stopped")
local sent_log = events()
check(sent_log:find("trace\tsent by this game chat.sendChat, by test.lua:%d+[^\n]*, data la la la\tthis PC\t1\n"), "but is traced: " .. sent_log)
ScriptSupportTask:reportTaskToHost(2, { "answer", {} })
check(crossed == 2 and events() == "", "the game's own reports are not traced")
WorldMgr = nil
check(not task(3, { ["5"] = { bomb } }), "a bomb hidden in a bundle is refused")
check(not task(4, { { i = 5, p = bomb } }), "a bomb hidden in a packed message is refused")
check(not task(10011, { 5 }) and not task(10107, {}), "a task only a host sends is refused")
check(not task("5", bomb), "a task number sent as text is refused")
check(task(1, { name = "Player.Click", params = {} }) and called[1] == "event Player.Click", "a player's own trigger event arrives")
check(task(2, { "answer", {} }) and called[1] == "task answer", "a player's answer arrives")
check(task(10203, { event = "invatefriend", destUin = 1 }), "a friend invitation event arrives")
check(task(10106, { "minivip", 2 }), "a game message arrives")
called = {}
ScriptSupportTask:receiveTaskForPlayer(5, box(bomb)) -- without CurMainPlayer the game itself ignores it
CurMainPlayer = { getUin = function() return 1000000444 end }
ScriptSupportTask:receiveTaskForPlayer(5, box(bomb))
check(#called == 1, "the host's own broadcast to players still arrives")
check(not room("MULTI_MAP_TELEPORT_TOHOST"), "a teleport command is refused")
events()
check(not room("MULTI_MAP_TELEPORT_TOHOST", box({ player_uin = 1000000333 })), "also when the sender is known")
check(events() == "command\tMULTI_MAP_TELEPORT_TOHOST\t1000000333\t1\n", "and then the sender is reported")

-- Items from a map's shop: the message the cheat menu sends, and a real purchase, which looks the same
check(room(ITEM, item(1000000333)), "one item arrives, it may be a purchase")
check(events() == "item\titem 15056 x999, no order, sender not given\t1000000333\t1\n", "and is reported")
free = 0
for _ = 1, 50 do if room(ITEM, item(1000000333)) then free = free + 1 end end
check(free == 4, "an item flood is cut (" .. free .. ")")
check(events():find("command\t" .. ITEM .. " (too many)\t?\t1\n", 1, true), "and reported")
check(room(ITEM, item(1000000334, "1000000334")), "another player's own purchase arrives")
check(not room(ITEM, item(1000000335, 1000000333)), "an item for someone else is refused")
free = 0
for i = 1, 200 do if room(ITEM, item(2000000000 + i)) then free = free + 1 end end
check(free == 19, "a flood under many names is cut (" .. free .. ")")
pass(11)
check(room(ITEM, item(1000000333)), "a later purchase arrives")
check(room(ITEM, box("text")) and room(ITEM, "no json"), "a message that is not a table is left to the game")

-- 2. Forged kicks, exactly as the menu sends them: routemore(event, target, 0) arrives as (sender, 0) ------------------
events()
for _, name in ipairs({ "gm.kick", "device_limit_kick", "data.capture", "punisher.warning", "punisher.mute", "report.log", "sys.resetnick.update", "gm" }) do
    check(not event(name, 1000000333, 0), "forged " .. name .. " is refused")
    check(not event(name, "1000000333", 0), "forged " .. name .. " with the sender as text is refused")
end
check(not event("gm.kick", 1000000333, { FreezeEndTime = 1 }), "a forged kick with a table is refused")
check(not event("gm.kick", 0) and not event("data.capture", 54188) and not event("gm.kick"), "a kick without a sender is refused")
check(events():find("kick\tgm.kick\t1000000333\t1\n", 1, true), "a refused kick is reported with its sender")
check(event("gm.kick", { FreezeEndTime = 5 }) and got[1][2].FreezeEndTime == 5, "a real ban from the server arrives")
check(event("device_limit_kick", {}), "a real login on another device arrives")
check(event("gm", "some_method", 1), "the server's own gm call arrives")
for _, name in ipairs({ "data.update", "mail.update", "chat_query", "recharge.pc", "mapbag.update", "buddy", "team" }) do
    check(event(name, 1000000333, 7) and got[1][3] == 7, name .. " is left alone")
end

-- 3. Spam ---------------------------------------------------------------------------------------------------------
local tip = { Type = "NotifyTips", Text = "hello" }
check(not event("teamservice.notifyMember", 1000000333, tip), "a notice from a stranger is refused")
check(event("teamservice.notifyMember", leader, tip), "a notice from the team leader arrives")
check(not event("InviteJoinRoom", 1000000333, {}) and event("InviteJoinRoom", host, {}), "only the room's host can call players back")
check(not event("SocialHallDataMgr.organize_team_resp", 1000000333, { code = 0, teamid = 5 }), "being pulled into a stranger's team is refused")
Hall:ReqOrganizeTeam(1000000555, "token")
check(hall_requests == 1, "asking for a team still works")
check(event("SocialHallDataMgr.organize_team_resp", 1000000555, { code = 0, teamid = 5 }), "the answer to one's own request arrives")
check(not event("SocialHallDataMgr.organize_team_resp", 1000000555, { code = 0, teamid = 5 }), "but only once")

local arrived = 0
for i = 1, 100 do if event("FriendTraceMgr.trace_confirm_req", 1000000333, { playerName = "a" }) then arrived = arrived + 1 end end
check(arrived == 3, "a flood from one player is cut (" .. arrived .. ")")
check(event("FriendTraceMgr.trace_confirm_req", 1000000666, { playerName = "b" }), "another player still gets through")
pass(11)
check(event("FriendTraceMgr.trace_confirm_req", 1000000333, { playerName = "a" }), "and so does the first one later")
arrived = 0
for i = 1, 100 do if event("gamesettle.give_a_like", 2000000000 + i, {}) then arrived = arrived + 1 end end
check(arrived == 25, "a flood from many accounts is cut (" .. arrived .. ")")
check(not event("FriendTraceMgr.trace_confirm_req", 1000000777, { playerName = ("x"):rep(5000) }), "lag text is refused")

local invite = { msg = "transfer_invited", inviterUin = 1, inviterName = "An", beInvitedUin = 2 }
check(room("TELEPORT_SEND_INVITE_TOCLIENT", box(invite)), "a normal teleport invitation arrives")
check(not room("TELEPORT_SEND_INVITE_TOCLIENT", box(invite) .. (" "):rep(18000)), "a lag invitation is refused")
arrived = 0
for i = 1, 50 do if room("TELEPORT_SEND_INVITE_TOHOST", box(invite)) then arrived = arrived + 1 end end
check(arrived == 5, "an invitation flood is cut (" .. arrived .. ")")
arrived = 0
for i = 1, 500 do if room("ACTOR_SET_ATTR_TOTRACKINGPLAYERS") then arrived = arrived + 1 end end
check(arrived == 500, "ordinary room traffic is not limited")

events()
for i = 1, 300 do event("gm.kick", 1000000333, 0) end
pass(11)
local flood = events()
local _, lines = flood:gsub("kick\tgm.kick", "")
check(lines == 1 and flood:find("kick\tgm.kick\t1000000333\t30%d"), "a flood is one line with a count")
for i = 1, 1000 do event("gm.kick", 3000000000 + i, 0) end
_, lines = events():gsub("\n", "")
check(lines <= 64, "many senders cannot flood the log")

-- Each switch on its own ------------------------------------------------------------------------------------------
flags(1)
check(event("gm.kick", 1000000333, 0) and not task(5, bomb) and event("teamservice.notifyMember", 1000000333, tip), "only commands")
flags(2)
check(not event("gm.kick", 1000000333, 0) and task(5, bomb) and room("MULTI_MAP_TELEPORT_TOHOST"), "only kicks")
flags(4)
check(event("gm.kick", 1000000333, 0) and task(5, bomb) and not event("teamservice.notifyMember", 1000000333, tip), "only spam")
check(room(ITEM, item(1000000335, 1000000333)), "items belong to the commands switch")
flags(7)

-- Kicking a player who keeps sending refused commands ---------------------------------------------------------------
-- The game's real IsRoomOwner; the rest of the room is written in C++, so these stand-ins record what is asked of it.
local common = script("script/ui/mobile/uicommon.lua")
local owner_at = common:find("function IsRoomOwner()", 1, true)
run("owner", common:sub(owner_at, select(2, common:find("\r?\nend\r?\n", owner_at))))
local ME, calls, in_game, room_type, rented = 1000000999, {}, true, 1, false
local present = {}
local function in_room(...) present = {} for _, uin in ipairs({ ... }) do present[uin] = true end end
local old_game, old_host = ClientCurGame, host
host = ME
ClientCurGame = {
    getHostUin = function() return host end, isInGame = function() return in_game end,
    findPlayerInfoByUin = function(_, uin) return present[uin] and { uin = uin } or nil end,
}
RentPermitCtrl = { IsRentRoom = function() return rented end }
AccountManager.getUin = function() return ME end
AccountManager.getMultiPlayer = function() return room_type end
AccountManager.sendToClientKickInfo = function(_, why, uin) calls[#calls + 1] = "tell " .. why .. " " .. uin end
AccountManager.requestRoomKickPlayer = function(_, uin) calls[#calls + 1] = "kick " .. uin present[uin] = nil end
-- `each` refused commands a second for some seconds, then what was asked of the game
local BAD, GOOD = 1336960787, 1000000334
local bomb_box = box(bomb)
-- A command as the engine delivers it: the packet first, then the call with the ID the packet carried.
local TASK = 0x178A
local function command(claimed, from)
    receive(claimed, from or claimed, TASK)
    SSTaskReceiveForHost(claimed, 5, BOMB .. bomb_box)
end
local function spam(uin, each, seconds, from)
    calls = {}
    for _ = 1, seconds do
        for _ = 1, each do command(uin, from) end
        pass(1)
    end
    pass(2)
    return table.concat(calls, ", ")
end
local KICKED = "tell 0 " .. BAD .. ", kick " .. BAD
local function fresh() later(20) flags(1) pass(12) flags(1 + 8 + 20 * 256) in_room(BAD, GOOD) pass(1) events() end

flags(1) in_room(BAD, GOOD) pass(2)
check(spam(BAD, 50, 5) == "" and present[BAD], "with the switch off nobody is kicked")
flags(8 + 20 * 256) pass(2)
check(spam(BAD, 50, 5) == "", "nor while commands are not filtered")
fresh()
check(spam(BAD, 1, 2) == "", "one or two commands do not kick")
fresh()
check(spam(BAD, 500, 1) == "", "nor does one short burst")
fresh()
check(spam(BAD, 1, 30) == "", "nor one command a second, below the limit")
fresh()
check(spam(BAD, 7, 4) == KICKED, "a steady flood does: told first, then removed, once")
check(present[GOOD], "and nobody else")
local kick_log = events()
check(kick_log:find("autokick\tkicked, %d+ refused commands\t" .. BAD .. "\t1\n"), "and it is reported: " .. kick_log)
pass(5)
check(not events():find("still in the room", 1, true), "and seen to be gone")
in_room(BAD, GOOD) pass(10)
check(spam(BAD, 7, 4) == KICKED, "coming back to do it again gets the same")
fresh()
flags(1 + 8 + 100 * 256)
check(spam(BAD, 7, 9) == "", "the limit can be raised")
fresh()
command(BAD)
check(spam(GOOD, 2, 3) == "", "players are counted apart")
fresh() present[BAD] = nil
check(spam(BAD, 50, 5) == "", "somebody who is not in the room is not kicked")
fresh() room_type = 2
check(spam(BAD, 50, 5) == "", "a guest never kicks")
fresh() room_type, host = 1, GOOD
check(spam(BAD, 50, 5) == "", "nor does anybody but the host")
fresh() host, rented = ME, true
check(spam(BAD, 50, 5) == "", "nor in a rented room")
fresh() rented, in_game = false, false
check(spam(BAD, 50, 5) == "", "nor outside a game")
fresh() in_game = true
for _ = 1, 500 do SSTaskReceiveForHost(BAD, 1, box({ name = "Player.Click", params = {} })) end
check(spam(BAD, 0, 5) == "", "what the game itself sends never counts")
fresh()
for _ = 1, 5 do for _ = 1, 20 do room(ITEM, item(GOOD, BAD)) room("MULTI_MAP_TELEPORT_TOHOST", box({ player_uin = BAD })) end pass(1) end
calls = {} pass(2)
check(#calls == 0 and present[BAD], "an ID written inside a message does not count")
fresh()
for _ = 1, 3 do for _ = 1, 10 do command(BAD) end now = now + 1 end
flags(1) calls = {} pass(3)
check(#calls == 0, "switching it off stops a kick that is due")
fresh()
for _ = 1, 3 do for _ = 1, 10 do command(BAD) end pass(1) end
calls = {} in_game = false pass(3) in_game = true
check(#calls == 0, "leaving the room drops a kick under way")
fresh()
AccountManager.requestRoomKickPlayer = function(_, uin) calls[#calls + 1] = "kick " .. uin end
check(spam(BAD, 7, 4) == KICKED, "a kick the game ignores is not repeated at once")
pass(3)
check(events():find("autokick\tstill in the room or back again\t" .. BAD, 1, true), "and is reported")
fresh()
local before = receive(1, 1, 7)
check(receive(1, 1, 7) == before + 1 and before > 0, "every packet still reaches the game, unchanged")
check(spam(GOOD, 7, 4, BAD) == KICKED and present[GOOD], "whoever uses another player's ID is the one kicked")
local forged_log = events()
check(forged_log:find("autokick\tsends commands under the ID " .. GOOD .. ", real ID\t" .. BAD, 1, true), "and named: " .. forged_log)
fresh() present[ME] = true
check(spam(ME, 7, 4, BAD) == KICKED and present[ME], "also when it is the host's ID")
fresh()
for _ = 1, 4 do receive(GOOD, GOOD, TASK) end
check(spam(GOOD, 7, 4, BAD) == KICKED and present[GOOD], "even while that player sends their own reports")
fresh()
for i = 1, 200 do receive(3000 + i, BAD, TASK) end
receive(GOOD, GOOD, TASK)
check(spam(GOOD, 7, 4, BAD) == KICKED and present[GOOD], "making up many IDs does not hide it")
fresh()
for i = 1, 200 do receive(3000 + i, BAD, 0x178B) end
check(spam(GOOD, 7, 4) == "tell 0 " .. GOOD .. ", kick " .. GOOD, "other messages are not noted")
fresh() events()
check(spam(BAD, 50, 5, 77) == "" and present[BAD], "through a relay the sender is unknown, so nobody is kicked")
check(events():find("autokick\tnot kicked, no player here has the ID\t77", 1, true), "and that is reported")
fresh()
calls = {}
for _ = 1, 5 do for _ = 1, 50 do SSTaskReceiveForHost(BAD, 5, BOMB) end pass(1) end
pass(2)
check(#calls == 0 and present[BAD], "without the sender check nobody is kicked")
check(events():find("autokick\tcannot tell who sends commands under the ID\t" .. BAD, 1, true), "and that is reported too")
fresh()
receive(BAD, BAD, TASK) later(11) calls = {}
for _ = 1, 5 do for _ = 1, 9 do SSTaskReceiveForHost(BAD, 5, BOMB) end pass(1) end
check(#calls == 0, "what was noted long ago no longer counts")
fresh() in_room(BAD, ME)
AccountManager.getUin = function() return tostring(ME) end
check(spam(ME, 50, 5) == "" and present[ME], "the host is never kicked, however many commands carry their ID")
AccountManager.getUin = function() return ME end
fresh()
AccountManager.getUin = function() error("gone") end
check(spam(BAD, 50, 5) == "" and not task(5, bomb, BOMB), "when the kick breaks, commands are still refused")
check(events():find("error\tautokick\t", 1, true), "and the launcher is told")
ClientCurGame, host = old_game, old_host
AccountManager.getUin = nil
flags(7) pass(2)

-- When the game replaces things itself ----------------------------------------------------------------------------
SandboxLuaMsg.Execute = function(self, handle, content) self.pool[handle].function_(unbox(content)) end -- its own fix does this
check(room("MULTI_MAP_TELEPORT_TOHOST"), "the game's own fix drops the filter")
pass(2)
check(not room("MULTI_MAP_TELEPORT_TOHOST") and room("MOB_SADDLE_CHANGE_TOTRACKINGPLAYERS"), "and the filter comes back over it")
account_service = new_service()
for _, name in ipairs(EVENTS) do listen_to(account_service, name) end
pass(2)
check(not event("gm.kick", 1000000333, 0) and event("data.update"), "a new connection is covered too")
TeamupServiceBroken, Team.IsLeader = Team.IsLeader, function() error("broken") end
check(not event("teamservice.notifyMember", leader, tip), "a sender that cannot be checked is refused")
Team.IsLeader = TeamupServiceBroken

-- Off again -------------------------------------------------------------------------------------------------------
flags(0)
check(task(5, bomb) and event("gm.kick", 1000000333, 0) and room("MULTI_MAP_TELEPORT_TOHOST"), "off means off at once")
pass(2)
check(rawget(account_service, "on") == nil and account_service.on == Service.on, "the game has its own functions back")
check(events():find("removed\ttasks", 1, true), "and the launcher is told")
flags(7)
pass(2)
check(not task(5, bomb) and not event("gm.kick", 1000000333, 0), "and on again")

-- Nothing thrown at the filters may raise an error in the game or break them
local junk = { nil, 0, -1, 0 / 0, 1e300, "", "\0", ("x"):rep(100000), {}, { {} }, true, print, "5", "1000000333" }
events()
for i = 1, 14 do
    for k = 1, 14 do
        pcall(SSTaskReceiveForHost, junk[i], 5, junk[k])
        check(pcall(account_service.on, account_service, "gm.kick", junk[i], junk[k]), "junk event")
        check(pcall(account_service.on, account_service, "teamservice.notifyMember", junk[i], junk[k]), "junk notice")
        check(pcall(account_service.on, account_service, "FriendTraceMgr.trace_confirm_req", junk[i], junk[k]), "junk request")
    end
end
check(not events():find("error\t", 1, true), "no filter failed")
check(#threadpool.env.errorlist == 0 and threadpool.free_count() == 20, "the game's thread pool is untouched")

local start = clock()
for i = 1, 200000 do account_service:on("nobody.listens", 1) end
local each = (clock() - start) / 200000 * 1e6
real_print(("%d checks, %d failures; an event costs %.1f microseconds with the filters on"):format(passed + failures, failures, each))
if failures > 0 then error("failed") end
