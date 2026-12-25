/*
 * Tries loadguard.bin on a real liblua.dll in an ordinary program, never in the game:
 *   test.exe liblua.dll loadguard.bin start_announcement.bin [data files...]
 * Installs the block the way the launcher does, then checks attacks, harmless data, real data files (each must give
 * the same table with and without the guard) and random token soup (nothing accepted may touch a global or call).
 */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>

typedef struct lua_State lua_State;
static lua_State *(*newstate)(void);
static void (*openlibs)(lua_State *);
static int (*loadbuffer)(lua_State *, const char *, size_t, const char *);
static int (*vpcall)(lua_State *, int, int, int, void *); /* this build has the resumable VM patch: no lua_pcall */
static const char *(*tolstring)(lua_State *, int, size_t *);
static void (*settop)(lua_State *, int);
static int (*toboolean)(lua_State *, int);
static void (*pushlstring)(lua_State *, const char *, size_t);
static void (*setfield)(lua_State *, int, const char *);
#define GLOBALS (-10002)

/* As in loadguard.c. */
#define REPORT_HEADER 12
#define SLOTS 16
#define SLOT_SIZE (128 * 1024)
#define SLOT_TEXT (SLOT_SIZE - 8)

static BYTE *site, *cave;
static LONG original, patched;
static LONG *report;
static struct { DWORD length; char text[65536]; } known;
static int failures;

static void guard(int on) { *(LONG *)(site + 1) = on ? patched : original; }

static void install(HMODULE lua, const char *blob_path)
{
    FILE *f = fopen(blob_path, "rb");
    cave = VirtualAlloc(0, 65536, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    report = VirtualAlloc(0, REPORT_HEADER + SLOTS * SLOT_SIZE, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    size_t n = fread(cave, 1, 65536, f);
    fclose(f);
    DWORD real = (DWORD)GetProcAddress(lua, "luaL_loadbuffer"), old;
    int found = 0;
    for (size_t i = 0; i + 4 <= n; i++)
    {
        DWORD v;
        memcpy(&v, cave + i, 4);
        if (v == 0x5AFE0001) { memcpy(cave + i, &real, 4); found += 1; }
        if (v == 0x5AFE0002) { memcpy(cave + i, &report, 4); found += 16; }
        if (v == 0x5AFE0003) { DWORD at = (DWORD)&known; memcpy(cave + i, &at, 4); found += 256; }
    }
    site = (BYTE *)lua + 0x41C8;
    if (found != 273 || *site != 0xE8 || (DWORD)(site + 5) + *(DWORD *)(site + 1) != real) { puts("cannot install"); exit(2); }
    VirtualProtect(site, 5, PAGE_EXECUTE_READWRITE, &old);
    original = *(LONG *)(site + 1);
    patched = (LONG)cave - (LONG)(site + 5);
}

static const char HELPERS[] =
    "function safe(txt) local f = loadstring('do local ret =\\n' .. txt .. '\\n\\nreturn ret end')\n"
    " if not f then return nil end return f() end\n"
    "function safe2(txt) local f = loadstring('do local ret=' .. txt .. ' return ret end') if f then return f() end end\n"
    "function totable(txt) return loadstring('return ' .. txt)() end\n"
    "function dump(v, d) d = d or 0 if type(v) ~= 'table' then return type(v) .. ':' .. tostring(v) end\n"
    " if d > 50 then return 'deep' end\n"
    " local k = {} for a, b in pairs(v) do k[#k + 1] = '[' .. dump(a, d + 1) .. ']=' .. dump(b, d + 1) end\n"
    " table.sort(k) return '{' .. table.concat(k, ',') .. '}' end\n"
    /* Runs an accepted chunk with traps: any global read or write is a bypass, and so is any call: with
       every global trapped there is nothing to call, so trying shows up as an error. */
    "function trapped(prefix, txt, suffix) hit = false\n"
    " local f = loadstring(prefix .. txt .. suffix) if not f then return 0 end\n"
    " local trap = setmetatable({}, {__index = function() hit = true end, __newindex = function() hit = true end})\n"
    " setfenv(f, trap) local ok, e = pcall(f)\n"
    " if not ok and tostring(e):find('attempt to call') then hit = true end return hit and 2 or 1 end\n";

/* Runs a chunk that returns one value; the text of that value, or NULL on error. */
static const char *run(lua_State *L, const char *code)
{
    settop(L, 0);
    if (loadbuffer(L, code, strlen(code), "=test") || vpcall(L, 0, 1, 0, 0)) return NULL;
    return tolstring(L, -1, 0);
}

static void check(int ok, const char *what)
{
    if (ok) return;
    failures++;
    printf("FAIL: %s\n", what);
}

static void with_text(lua_State *L, const char *text, size_t n)
{
    settop(L, 0);
    pushlstring(L, text, n);
    setfield(L, GLOBALS, "input");
}

int main(int argc, char **argv)
{
    HMODULE lua = LoadLibraryA(argv[1]);
    if (!lua) { puts("cannot load liblua"); return 2; }
#define GET(v, n) v = (void *)GetProcAddress(lua, n)
    GET(newstate, "luaL_newstate"); GET(openlibs, "luaL_openlibs"); GET(loadbuffer, "luaL_loadbuffer");
    GET(vpcall, "lua_vpcall"); GET(tolstring, "lua_tolstring"); GET(settop, "lua_settop");
    GET(toboolean, "lua_toboolean"); GET(pushlstring, "lua_pushlstring"); GET(setfield, "lua_setfield");
    install(lua, argv[2]);
    lua_State *L = newstate();
    openlibs(L);
    if (loadbuffer(L, HELPERS, sizeof HELPERS - 1, "=helpers") || vpcall(L, 0, 0, 0, 0)) { puts(tolstring(L, -1, 0)); return 2; }

    /* Each sets pwned when it runs. The unguarded pass proves the attack is real. */
    static const char *attacks[] = {
        "(function() pwned = true return {} end)()", "{} pwned = true", "{a = (function() pwned = true end)()}",
        "{} end pwned = true do local ret = {}", "{} _G['pwned'] = true", "{} loadstring('pwned = true')()",
        "{} loadstring'pwned = true'()", "{} rawset(_G, 'pwned', true)", "{} for i = 1, 1 do pwned = true end",
        "{} --[[x]] pwned = true --\n", "{} --x\n pwned = true", "{[ [==[a]==] ] = 1} pwned = true",
        "{'\\'', \"\\\\\"} pwned = true", "{'a\\\nb'} pwned = true", "{} ret, pwned = 1, true",
        "{[ [=[ ]] ]=] ] = 1} pwned = true", "{} ; function pwned() end", "{} --[==[ ]] ]==] pwned = true",
        "{} while not pwned do pwned = true end", "{} repeat pwned = true until true",
        "{} local x = setmetatable({}, {__index = function() pwned = true end}) x = x.y",
        "{} do local f = loadstring f [[pwned = true]] () end",
    };
    char code[4096];
    for (int g = 0; g < 2; g++)
        for (int i = 0; i < (int)(sizeof attacks / sizeof *attacks); i++)
            for (int shape = 0; shape < 2; shape++)
            {
                with_text(L, attacks[i], strlen(attacks[i]));
                guard(g);
                sprintf(code, "pwned = nil pcall(%s, input) return pwned and 'yes' or 'no'", shape ? "safe2" : "safe");
                const char *r = run(L, code);
                sprintf(code, "attack %d (%s): guard %s, ran = %s", i, attacks[i], g ? "on" : "off", r ? r : "error");
                check(r && !strcmp(r, g ? "no" : "yes"), code);
            }
    guard(1);
    /* Harmless as code, but an operator on the wrong type crashes this liblua, so it must not get through either. */
    static const char *crashes[] = {"-true", "{-{}}", "1+nil", "'a'*2", "2/ret", "- 'x'", "'x'..{}", "{} .. 'x'"};
    for (int i = 0; i < (int)(sizeof crashes / sizeof *crashes); i++)
    {
        LONG refused = report[1];
        with_text(L, crashes[i], strlen(crashes[i]));
        run(L, "pcall(safe, input) pcall(totable, input)");
        check(report[1] == refused + 2, crashes[i]);
    }
    /* Not Lua at all: the same answer as without the guard, and no report. */
    static const char *invalid[] = {"error:auth_fail", "{\"a\":1}", "<html>", "{", "404 not found"};
    for (int i = 0; i < (int)(sizeof invalid / sizeof *invalid); i++)
    {
        LONG refused = report[1];
        char answer[2][256] = {"", ""};
        with_text(L, invalid[i], strlen(invalid[i]));
        for (int g = 0; g < 2; g++)
        {
            guard(g);
            const char *a = run(L, "local f, e = loadstring('do local ret =\\n' .. input .. '\\n\\nreturn ret end') return tostring(f) .. e");
            strncpy(answer[g], a ? a : "error", 255);
        }
        check(!strncmp(answer[0], "nil", 3) && !strcmp(answer[0], answer[1]) && report[1] == refused, invalid[i]);
    }
    /* Refused code answers nil and a message too, with nothing left over from compiling it. */
    const char *n = run(L, "local n = select('#', loadstring('return f()')) return tostring(n) .. type((loadstring('return f()')))");
    check(n && !strcmp(n, "2nil"), "what refused code returns");
    const char *r = run(L, "pwned = nil pcall(totable, '(function() pwned = true end)()') return pwned and 'yes' or 'no'");
    check(r && !strcmp(r, "no"), "StrToTable attack");

    /* The launcher gets the whole text, up to what a slot holds. */
    static const int sizes[] = {20, 1016, 1017, 5410, 90000, SLOT_TEXT - 31, SLOT_TEXT - 30, SLOT_TEXT + 5000};
    for (int i = 0; i < (int)(sizeof sizes / sizeof *sizes); i++)
    {
        int size = sizes[i], length = size + 31, kept = length < SLOT_TEXT ? length : SLOT_TEXT;
        char *text = malloc(size), *whole = malloc(length + 1);
        for (int k = 0; k < size; k++) text[k] = 'a' + k % 26;
        memcpy(text, "{f()}--", 7);
        sprintf(whole, "do local ret =\n%.*s\n\nreturn ret end", size, text);
        with_text(L, text, size);
        run(L, "pcall(safe, input)");
        LONG number = report[1];
        BYTE *slot = (BYTE *)report + REPORT_HEADER + (number - 1) % SLOTS * SLOT_SIZE;
        check(*(LONG *)slot == number && *(LONG *)(slot + 4) == length && !memcmp(slot + 8, whole, kept), "the whole text is kept");
        free(text);
        free(whole);
    }

    /* The game's own fix runs only when the launcher supplied it, and only byte for byte. */
    FILE *fix = fopen(argv[3], "rb");
    static char text[65536];
    int length = fix ? fread(text, 1, sizeof text, fix) : 0;
    if (fix) fclose(fix);
    check(length > 1000, "start_announcement.bin");
    memcpy(known.text, text, length);
    static const char *load = "local f = loadstring(input) return type(f == nil and nil or f())";
    with_text(L, text, length);
    LONG refused = report[1];
    r = run(L, load);
    check(!r && report[1] == refused + 1 && !report[2], "the fix is refused when it was not supplied");
    known.length = length;
    r = run(L, load);
    check(r && !strcmp(r, "table") && report[1] == refused + 1 && report[2] == 1, "the supplied fix runs");
    r = run(L, "SandboxLuaMsg = {pool = {{msgname_ = 'BATTLE_REPORT_DATA_TOCLIENT', function_ = function() ran = 1 end},"
               " {msgname_ = 'OTHER', function_ = function() other = 1 end}}} CJson = {decode = function() return {} end}"
               " local t = loadstring(input)() local s = t.startnotice.notice_select"
               " SandboxLuaMsg:Execute(1, '') SandboxLuaMsg:Execute(2, '') return tostring(s) .. tostring(ran) .. tostring(other)");
    check(r && !strcmp(r, "falsenil1"), "the fix drops only the message it names");
    LONG ran = report[2];
    for (int i = 0; i < length; i++)
    {
        text[i] ^= 1;
        with_text(L, text, length);
        run(L, "loadstring(input)");
        text[i] ^= 1;
    }
    with_text(L, text, length - 1);
    run(L, "loadstring(input)");
    text[length] = ' ';
    with_text(L, text, length + 1);
    run(L, "loadstring(input)");
    check(report[2] == ran, "a changed copy of the fix is not let through");

    /* Data the game's own writers produce, and everyday Lua data. */
    static const char *good[] = {
        "{}", "{[\"a\"]=1,[2]=\"x\",[3]={[\"b\"]=true}}", "{a=1,b=-2.5e+3,c='x',d=nil,e=false}", "{1,2;3,}",
        "{[\"a\"]={}}ret[\"b\"]=ret[\"a\"]ret[\"c\"][\"d\"]=ret[\"a\"]" , "'text'", "12", "{x=[[long\n]]}",
        "{--comment\na=1}", "{[\"s\"]=\"q\\\"(os.exit())\\\n\"}", "{n=60*60*24-1, m = - 5}", "{ret=1,[ 'end' ]=2}", "{0x1F,.5,3.}",
        "{[\"utf\"]=\"\303\251\347\261\263\"}", "nil", "true", "{a='x' .. \"y\"\n..'z'}",
    };
    for (int i = 0; i < (int)(sizeof good / sizeof *good); i++)
    {
        char *plain = NULL;
        with_text(L, good[i], strlen(good[i]));
        for (int g = 0; g < 2; g++)
        {
            guard(g);
            LONG refused = report[1];
            r = run(L, "local ok, v = pcall(safe, input) return ok and dump(v) or 'error'");
            if (!g) plain = strdup(r ? r : "?");
            else check(r && !strcmp(r, plain) && report[1] == refused, good[i]);
        }
    }

    int files = 0;
    for (int i = 4; i < argc; i++)
    {
        FILE *f = fopen(argv[i], "rb");
        if (!f) { check(0, argv[i]); continue; }
        fseek(f, 0, SEEK_END);
        long n = ftell(f);
        rewind(f);
        char *text = malloc(n + 1), *plain = NULL;
        fread(text, 1, n, f);
        fclose(f);
        with_text(L, text, n);
        for (int g = 0; g < 2; g++)
        {
            guard(g);
            LONG refused = report[1];
            r = run(L, "local v = safe2(input) return type(v) == 'table' and dump(v) or 'not a table'");
            if (!g) { plain = strdup(r ? r : "error"); if (r && *r == '{') files++; else printf("skip (not data even without the guard): %s\n", argv[i]); }
            else check(!strcmp(r ? r : "error", plain) && (*plain != '{' || report[1] == refused), argv[i]);
        }
        free(text);
        free(plain);
    }

    /* Token soup. The seed is fixed so a failure repeats. */
    static const char *tokens[] = {
        "{", "}", "[", "]", "[[", "]]", "[=[", "]=]", "(", ")", "=", "==", ",", ";", ".", "..", ":", "\"", "'", "\\",
        "--", "--[[", "\n", " ", "ret", "ret", "a", "os", "x=", "end", "do", "return", "local", "nil", "true", "1", "1e",
        "0x", "'s'", "\"s\"", "{}", "['a']", "[1]", "-", "+", "*", "#", "%", "\r", "function", "ret['a']", "'s'", "..", "\t", "\\\n", "\0",
    };
    srand(20261225);
    guard(1);
    int accepted = 0, bypass = 0;
    const int rounds = 400000;
    for (int i = 0; i < rounds; i++)
    {
        char text[256];
        size_t n = 0;
        text[0] = 0;
        if (rand() % 2) { strcpy(text, "{}"); n = 2; }
        for (int k = 1 + rand() % 9; k > 0; k--)
        {
            int pick = rand() % (int)(sizeof tokens / sizeof *tokens);
            size_t t = pick == sizeof tokens / sizeof *tokens - 1 ? 1 : strlen(tokens[pick]);
            memcpy(text + n, tokens[pick], t);
            n += t;
        }
        with_text(L, text, n);
        r = run(L, i % 2 ? "return trapped('do local ret =\\n', input, '\\n\\nreturn ret end')" : "return trapped('return ', input, '')");
        if (!r) continue;
        if (*r != '0') accepted++;
        if (*r == '2') { if (bypass++ < 5) printf("BYPASS: %.*s\n", (int)n, text); }
    }
    check(!bypass, "random text got through and did something");
    printf("%d attacks, %d data samples, %d real files, %d random texts (%d accepted, %d bypasses), %d failures\n",
        (int)(sizeof attacks / sizeof *attacks), (int)(sizeof good / sizeof *good), files, rounds, accepted, bypass, failures);
    return failures != 0;
}
