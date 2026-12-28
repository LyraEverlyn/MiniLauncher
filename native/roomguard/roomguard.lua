-- Runs once inside the game, started by roomguard.c. Puts three filters in front of the functions that receive messages
-- from other players. Nothing here changes a game file, and with every filter off the game's own functions are put back.
-- Returns false while the game is still starting, so that it is tried again.
-- bridge(line) reports to the launcher; every call returns the filters that are on. origin(id) says which connection the
-- room tasks under that ID came over in the last ten seconds: the ID itself, another ID that forged it, or 0 for unknown.
local bridge, origin = ...
local COMMANDS, KICKS, SPAM, AUTO_KICK = 1, 2, 4, 8 -- as in RoomGuard.cs

local type, tostring, tonumber, pairs, pcall, rawget, rawset = type, tostring, tonumber, pairs, pcall, rawget, rawset
local time, sub, match, floor = os.time, string.sub, string.match, math.floor

local pool = rawget(_G, "threadpool")
if type(pool) ~= "table" or type(pool.timer) ~= "function" or not (pool.env and pool.env.msec) then return false end

local function on(filter) return bridge() % (filter * 2) >= filter end

-- Reports --------------------------------------------------------------------------------------------------------

-- The first of a kind is reported at once, repeats as a running count every ten seconds: a flood must not flood the log.
local counts, kinds, last_flush = {}, 0, time()

local function report(line, count) bridge(line .. "\t" .. count) end

local function refused(filter, what, from)
    local line = filter .. "\t" .. sub(tostring(what), 1, 100) .. "\t" .. sub(tostring(from or "?"), 1, 20)
    local entry = counts[line]
    if not entry then
        if kinds >= 200 then
            line = filter .. "\t(others)\t?"
            entry = counts[line]
        end
        if not entry then
            kinds = kinds + 1
            counts[line] = { seen = 1, told = 1 }
            report(line, 1)
            return true
        end
    end
    entry.seen = entry.seen + 1
    return true
end

local function flush()
    if time() - last_flush < 10 then return end
    last_flush = time()
    for line, entry in pairs(counts) do
        if entry.seen > entry.told then
            entry.told = entry.seen
            report(line, entry.seen)
        end
    end
end

-- At most `most` of the same thing in ten seconds.
local windows, window_count = {}, 0
local function too_many(key, most)
    local now, window = time(), windows[key]
    if not window or now - window.start >= 10 or now < window.start then
        if not window then
            if window_count >= 500 then windows, window_count = {}, 0 end
            window_count = window_count + 1
        end
        windows[key] = { start = now, count = 1 }
        return false
    end
    window.count = window.count + 1
    return window.count > most
end

-- Kicking a player who keeps sending refused commands -------------------------------------------------------------

-- How many refused commands within ten seconds it takes, or false when the switch is off. The launcher sets both.
local function kick_after()
    local flags = bridge()
    return flags % 16 >= AUTO_KICK and floor(flags / 256) > 0 and floor(flags / 256)
end

local function is_room_host(uin) return ClientCurGame and ClientCurGame:getHostUin() == uin end

local MIN_SECONDS = 3       -- the commands must be spread over this many different seconds: one burst is not enough
local KICK_AGAIN_AFTER = 10
local me                    -- this player's Mini ID
local senders, sender_count = {}, 0
local kicks = {}            -- Mini ID -> { at, stage }
local reported, reports = {}, 0

local function report_once(line, uin)
    if reported[line .. uin] or reports >= 50 then return end
    reported[line .. uin], reports = true, reports + 1
    report("autokick\t" .. line .. "\t" .. uin, 1)
end

-- The ID a command arrives under is written by the sender, so it may be somebody else's. origin() knows which
-- connection used it, and that is who gets counted. Commands that cannot be traced count for nobody.
local function count_refused(player)
    local after, claimed, now = kick_after(), tonumber(player), time()
    if not after or not claimed or claimed <= 0 then return end
    local uin = origin(claimed)
    if uin == 0 then return report_once("cannot tell who sends commands under the ID", claimed) end
    if uin ~= claimed then report_once("sends commands under the ID " .. claimed .. ", real ID", uin) end
    local entry = senders[uin]
    if not entry then
        if sender_count >= 100 then senders, sender_count = {}, 0 end
        sender_count = sender_count + 1
        entry = {}
        senders[uin] = entry
    end
    if not entry.start or now - entry.start >= 10 or now < entry.start then
        entry.start, entry.count, entry.seconds, entry.last = now, 0, 0, nil
    end
    entry.count = entry.count + 1
    if entry.last ~= now then entry.last, entry.seconds = now, entry.seconds + 1 end
    entry.due = entry.due or entry.count >= after and entry.seconds >= MIN_SECONDS
end

-- Only in a room that runs on this PC and belongs to this player. On a rented server the game kicks another way.
local function is_hosting()
    if not (IsRoomOwner and IsRoomOwner() == true) then return false end
    me = tonumber(AccountManager:getUin())
    return me and is_room_host(me) and not (RentPermitCtrl and RentPermitCtrl:IsRentRoom())
end

-- Whoever may be kicked: in this room, and never this player.
local function is_guest(uin) return uin ~= me and ClientCurGame:findPlayerInfoByUin(uin) ~= nil end

-- Once a second, never while a message is being handled. The same two calls as the game's own kick button and its
-- blacklist: tell the player that the host is removing them, then a moment later remove them.
local function kick_spammers()
    local now = time()
    if not kick_after() or not is_hosting() then
        senders, sender_count, kicks = {}, 0, {}
        return
    end
    for uin, kick in pairs(kicks) do
        if kick.stage == "told" then
            kick.stage, kick.at = "removed", now
            if is_guest(uin) then
                AccountManager:requestRoomKickPlayer(uin)
                report("autokick\tkicked, " .. kick.count .. " refused commands\t" .. uin, 1)
            end
        elseif kick.stage == "removed" and now - kick.at >= 3 then
            kick.stage = "checked"
            if is_guest(uin) then report("autokick\tstill in the room or back again\t" .. uin, 1) end
        elseif now - kick.at >= KICK_AGAIN_AFTER then
            kicks[uin] = nil
        end
    end
    for uin, entry in pairs(senders) do
        if entry.due and not kicks[uin] then
            senders[uin], sender_count = nil, sender_count - 1
            if is_guest(uin) then
                kicks[uin] = { stage = "told", at = now, count = entry.count }
                AccountManager:sendToClientKickInfo(0, uin)
            elseif uin ~= me then
                -- A room can go through the game's relay server, and then every packet comes from that.
                report_once("not kicked, no player here has the ID", uin)
            end
        elseif now - entry.start >= 10 or now < entry.start then
            senders[uin], sender_count = nil, sender_count - 1
        end
    end
end

-- Commands sent to the room's host --------------------------------------------------------------------------------

-- The only tasks the game's own client ever sends to a host. HOST_BordCast (5), which calls any room service by name,
-- is only ever sent the other way, from the host to the players. So are the bundles (3, 4) that could hide one.
local FROM_CLIENT = { [1] = true, [2] = true, [10105] = true, [10106] = true, [10203] = true }

-- Which Lua code led here, nearest first. A message from the network has none: only the game's own receiving function.
local function callers()
    local getinfo, found = debug and debug.getinfo, {}
    for level = 2, 40 do
        local info = getinfo and getinfo(level, "Sl")
        if not info or #found == 4 then break end
        if info.what ~= "C" and not info.short_src:find("MiniLauncher", 1, true) then
            found[#found + 1] = sub(match(info.short_src, "[^/\\]*$"), 1, 30) .. ":" .. info.currentline
        end
    end
    return #found > 0 and table.concat(found, " < ") or "no Lua code"
end

local MOST_TRACED = 20
local traced, traces = {}, 0

-- Once for each kind of command: where it came from and how it starts, to tell a forged one from the game's own.
local function trace(way, what, text, who)
    if traced[way .. what] or traces >= MOST_TRACED then return end
    traced[way .. what], traces = true, traces + 1
    local line = way .. " " .. sub(what, 1, 50) .. ", by " .. callers() .. ", data " .. sub(tostring(text), 1, 70)
    report("trace\t" .. sub(line:gsub("%c", " "), 1, 215) .. "\t" .. sub(tostring(who), 1, 20), 1)
end

local function refuse_task(_, player, task, json)
    if FROM_CLIENT[tonumber(task)] or not on(COMMANDS) then return false end
    local what = "task " .. tostring(task)
    if tonumber(task) == 5 then
        local service, method = match(tostring(json), '^%s*%[%s*"([%w_]+)"%s*,%s*"([%w_]+)"')
        what = service and service .. "." .. method or "HOST_BordCast"
    end
    pcall(trace, "received", what, json, player)
    pcall(count_refused, player)
    return refused("command", what, player)
end

-- The same commands leaving this game: only watched, never stopped. The game itself does not send them to a host.
local function note_sent(_, task, data)
    if FROM_CLIENT[tonumber(task)] or not on(COMMANDS) then return false end
    local list = type(data) == "table" and data or {}
    local first = type(list[3]) == "table" and list[3][1] or ""
    trace("sent by this game", tostring(list[1]) .. "." .. tostring(list[2]), first, "this PC")
    return false
end

-- Room messages ---------------------------------------------------------------------------------------------------

-- Moves any players named in it to any map. The message does not say who sent it, so it cannot be checked.
local COMMAND_MESSAGES = { MULTI_MAP_TELEPORT_TOHOST = true }

-- Gives a player an item. The international version hands it out without asking the shop's server, and a real purchase
-- can look exactly like a forged one, so what is left gets through but is limited and reported.
local ITEM_MESSAGE = "DEVELOPERSTORE_EXTRASTOREITEM_TOHOST"

local function decode(content)
    local json = package.loaded.cjson
    local ok, value = pcall(json and json.decode, content)
    return ok and type(value) == "table" and value or {}
end

local MOST_ITEMS_REPORTED = 50 -- the sender chooses what these lines say, so they must not use up the whole log
local items_reported = 0

-- The game's own handlers read player_uin where the client never sends it, so the engine seems to add the sender there.
local function sender_of(message) return tonumber(message.player_uin) end

local function refuse_item(content)
    local message = decode(content)
    local to, sender = tonumber(message.role_id), sender_of(message)
    if sender and sender ~= to then return refused("command", ITEM_MESSAGE .. " (for someone else)", sender) end
    if too_many(ITEM_MESSAGE .. tostring(to), 5) or too_many(ITEM_MESSAGE, 25) then
        return refused("command", ITEM_MESSAGE .. " (too many)", sender)
    end
    items_reported = items_reported + 1
    if items_reported > MOST_ITEMS_REPORTED then return refused("item", "(others)") and false end
    refused("item", "item " .. tostring(tonumber(message.itemid)) .. " x" .. tostring(tonumber(message.itemnum)) ..
        (message.order_id and ", with an order" or ", no order") .. (sender and "" or ", sender not given"), to)
    return false
end

-- Pop-ups and notices: how many in ten seconds, and for invitations how long the whole message may be.
local NOTICES = {
    TELEPORT_SEND_INVITE_TOHOST = { 5, 2048 }, TELEPORT_SEND_INVITE_TOCLIENT = { 5, 2048 },
    TELEPORT_INVITE_CONFIRM_TOHOST = { 10, 2048 }, TELEPORT_INVITE_CONFIRM_TOCLIENT = { 10, 2048 },
    ACTION_INVITE_TOHOST = { 10, 2048 }, ACTION_INVITE_FROMHOST = { 10, 2048 },
    GIFT_SHOW_ON_MAP_TOHOST = { 10 }, GIFT_SHOW_ON_MAP_FROMHOST = { 10 },
    VOTE_KICK_OFF_PLAYER_START_TOHOST = { 3 }, VOTE_KICK_OFF_PLAYER_TOCLIENT = { 3 },
    OTHER_VOTE_KICK_OFF_PLAYER_TOCLIENT = { 30 },
    TRIGGER_STANDREPORTT_TOHOST = { 40 }, TRIGGER_STANDREPORTT_TOCLIENT = { 40 },
    AVATAR_SUMMON_TOHOST = { 10 },
}

local function refuse_message(self, handle, content)
    local entry = self.pool and self.pool[handle]
    local name = entry and entry.msgname_
    if not name then return false end
    if COMMAND_MESSAGES[name] then return on(COMMANDS) and refused("command", name, sender_of(decode(content))) end
    if name == ITEM_MESSAGE then return on(COMMANDS) and refuse_item(content) end
    local limit = NOTICES[name]
    if not limit or not on(SPAM) then return false end
    if limit[2] and #tostring(content) > limit[2] then return refused("spam", name .. " (too long)") end
    return too_many(name, limit[1]) and refused("spam", name)
end

-- Messages through the account server -----------------------------------------------------------------------------

-- Any player can have the server pass any event name to any Mini ID; the server puts the sender's ID in front of the
-- arguments. The server's own version of these events starts with a table instead, so a real ban or a login on another
-- device still gets through.
local KICK_EVENTS = {
    ["gm.kick"] = true, ["device_limit_kick"] = true, ["data.capture"] = true, ["punisher.warning"] = true,
    ["punisher.mute"] = true, ["report.log"] = true, ["sys.resetnick.update"] = true,
}

-- Events players do send each other: how many from one sender in ten seconds.
local SOCIAL_EVENTS = {
    ["SocialHallDataMgr.send_team_chat"] = 5, ["SocialHallDataMgr.organize_team_req"] = 5,
    ["FriendTraceMgr.trace_confirm_req"] = 3, ["FriendTraceMgr.trace_confirm_resp"] = 5,
    ["FriendTraceMgr.will_join_by_invite"] = 5, ["gamesettle.give_a_like"] = 5,
    ["TeamVocieManage.TeamVociceReport"] = 10, ["TeamVocieManage.TeamVocieOption"] = 10,
    ["TeamVocieManage.TeamVocieReqToTeamLead"] = 10,
}

local asked = {} -- who this player asked to form a team with, and when

local function is_team_leader(uin)
    local team = GetInst("TeamupService")
    return team and team:IsLeader(uin)
end

local function was_asked(uin)
    local at = asked[uin]
    asked[uin] = nil
    return at and time() - at <= 300
end

-- Events only one particular player has a reason to send.
local ONLY_FROM = {
    ["teamservice.notifyMember"] = is_team_leader,
    ["InviteJoinRoom"] = is_room_host,
    ["SocialHallDataMgr.organize_team_resp"] = was_asked,
}

local function has_long_text(value)
    if type(value) ~= "table" then return type(value) == "string" and #value > 500 end
    for _, v in pairs(value) do
        if type(v) == "string" and #v > 500 then return true end
    end
    return false
end

local function refuse_event(_, event, first, second)
    local sender = tonumber(first)
    if KICK_EVENTS[event] then
        return type(first) ~= "table" and on(KICKS) and refused("kick", event, sender)
    end
    if event == "gm" then return sender and on(KICKS) and refused("kick", event, sender) end

    local allowed, most = ONLY_FROM[event], SOCIAL_EVENTS[event]
    if not (allowed or most) or not on(SPAM) then return false end
    if allowed then
        local ok, yes = pcall(allowed, sender)
        return not (ok and yes) and refused("spam", event, sender)
    end
    if has_long_text(second) then return refused("spam", event .. " (too long)", sender) end
    -- The second limit is for a flood from many accounts.
    return (too_many(event .. tostring(sender), most) or too_many(event, most * 5)) and refused("spam", event, sender)
end

-- Putting the filters in place ------------------------------------------------------------------------------------

local hooks = {}
local MOST_REPLACED = 20

-- A filter that breaks must not break the game: the message goes through and the launcher is told.
local broken = {}
local function check(name, refuse, ...)
    local ok, answer = pcall(refuse, ...)
    if ok then return answer end
    if not broken[name] then
        broken[name] = true
        report("error\t" .. name .. "\t" .. sub(tostring(answer), 1, 100), 1)
    end
    return false
end

-- The game may replace one of these functions itself (its fix in start_announcement.lua does), so this is repeated.
-- Only the newest filter checks; one the game has wrapped or dropped just passes everything on.
local function install(name, owner, field, refuse)
    if type(owner) ~= "table" then return end
    local current, hook = owner[field], hooks[name]
    if type(current) ~= "function" then return end
    if hook and hook.owner == owner and hook.mine == current then return end
    local replaced = hook and hook.replaced + 1 or 0
    if replaced > MOST_REPLACED then
        if replaced == MOST_REPLACED + 1 then report("error\t" .. name .. "\tthe game keeps replacing it", 1) end
        if hook then hook.replaced = replaced end
        return
    end

    hook = { owner = owner, field = field, replaced = replaced, before = rawget(owner, field) }
    function hook.mine(...)
        if hooks[name] == hook and check(name, refuse, ...) then return end
        return current(...)
    end
    hooks[name] = hook
    rawset(owner, field, hook.mine)
    report("ready\t" .. name .. "\t", replaced)
end

local function remove_all()
    for name, hook in pairs(hooks) do
        -- One the game has since wrapped stays where it is and passes everything on.
        if hook.owner[hook.field] == hook.mine then rawset(hook.owner, hook.field, hook.before) end
        hooks[name] = nil
        report("removed\t" .. name .. "\t", 1)
    end
end

local function note_request(_, uin)
    if tonumber(uin) then asked[tonumber(uin)] = time() end
    return false
end

local function step()
    if bridge() == 0 then return remove_all() end
    local account, classes = rawget(_G, "AccountManager"), rawget(_G, "ClassList")
    install("events", type(account) == "table" and account.service, "on", refuse_event)
    install("tasks", rawget(_G, "ScriptSupportTask"), "receiveTaskForHost", refuse_task)
    install("sent", rawget(_G, "ScriptSupportTask"), "reportTaskToHost", note_sent)
    install("messages", rawget(_G, "SandboxLuaMsg"), "Execute", refuse_message)
    install("requests", type(classes) == "table" and rawget(classes, "SocialHallDataMgr"), "ReqOrganizeTeam", note_request)
end

local function tick()
    pcall(step)
    check("autokick", kick_spammers)
    pcall(flush)
end

tick()
pool:timer(1e9, 1, tick)
return true
