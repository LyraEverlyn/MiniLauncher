/*
 * Tries roomguard.bin and roomguard.lua on a real liblua.dll in an ordinary program, never in the game:
 *   test.exe liblua.dll roomguard.bin roomguard.lua test.lua loadguard.bin|- game-scripts-folder sendercheck.bin
 * Installs the block the way the launcher does, alone or behind loadguard.bin, then runs test.lua against the game's
 * own decompiled scripts. Those and liblua.dll belong to the game, so they are not in the repository.
 */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>

typedef struct lua_State lua_State;
static HMODULE lua;
#include "senders.h"

static int (*vpcall)(lua_State *, int, int, int, void *);
static int (*loadbuffer)(lua_State *, const char *, size_t, const char *);
static const char *(*tolstring)(lua_State *, int, size_t *);
static void (*pushlstring)(lua_State *, const char *, size_t);
static void (*pushcclosure)(lua_State *, void *, int);
static void (*pushinteger)(lua_State *, int);
static int (*tointeger)(lua_State *, int);
static int (*gettop)(lua_State *);
static void (*setfield)(lua_State *, int, const char *);
#define GLOBALS (-10002)

/* As in roomguard.c. */
#define SLOTS 64
static struct
{
    void *functions[10];
    struct senders *senders;
    const char *script;
    DWORD script_length, flags, started, busy, last, total;
    char name[16];
    struct { DWORD number, length; char text[248]; } slots[SLOTS];
} *room;
static DWORD seen;
static int leaks;
static int (*through)(lua_State *, const char *, size_t, const char *);

static char *read_file(const char *path, DWORD *length)
{
    FILE *f = fopen(path, "rb");
    if (!f) { printf("cannot read %s\n", path); exit(2); }
    fseek(f, 0, SEEK_END);
    long n = ftell(f);
    rewind(f);
    char *data = calloc(n + 1, 1);
    *length = fread(data, 1, n, f);
    fclose(f);
    return data;
}

static BYTE *block(const char *path)
{
    DWORD n;
    char *data = read_file(path, &n);
    BYTE *code = VirtualAlloc(0, n, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    memcpy(code, data, n);
    return code;
}

static void replace(BYTE *code, DWORD marker, DWORD value)
{
    for (int i = 0; i < 4000; i++)
        if (*(DWORD *)(code + i) == marker) { *(DWORD *)(code + i) = value; return; }
    puts("marker missing");
    exit(2);
}

/* flags(n) sets the filters, as the launcher does; events() returns what was reported since the last call. */
static int set_flags(lua_State *L) { room->flags = tointeger(L, 1); return 0; }
static int is_started(lua_State *L) { pushinteger(L, room->started); return 1; }
static int events(lua_State *L)
{
    static char all[SLOTS * 260];
    int n = 0;
    if (room->total - seen > SLOTS) seen = room->total - SLOTS;
    for (; seen < room->total; seen++)
    {
        if (room->slots[seen % SLOTS].number != seen + 1) { puts("bad slot"); exit(2); }
        n += sprintf(all + n, "%.*s\n", (int)room->slots[seen % SLOTS].length, room->slots[seen % SLOTS].text);
    }
    pushlstring(L, all, n);
    return 1;
}
/* receive(claimed, real, message) passes a packet through sendercheck.bin; returns how many the game has received. */
struct packet { BYTE address[0x18]; DWORD guid[2]; BYTE more[8]; DWORD length, bits; BYTE *data; };
static int received, damaged;
static void __attribute__((thiscall)) game_receives(void *connection, struct packet *p)
{
    received++;
    if (connection != &received || p->length != 13) damaged++;
}
static void(__attribute__((thiscall)) * sendercheck)(void *, struct packet *);
static int receive(lua_State *L)
{
    DWORD claimed = tointeger(L, 1), real = tointeger(L, 2), message = tointeger(L, 3);
    BYTE data[13] = {0x89, claimed >> 24, claimed >> 16, claimed >> 8, claimed, 1, 2, 3, 4, message, message >> 8, 0, 0};
    struct packet p = {.guid = {real, 0}, .length = 13, .data = data};
    sendercheck(&received, &p);
    pushinteger(L, damaged ? -1 : received);
    return 1;
}
static int later(lua_State *L) /* ages everything noted by so many seconds */
{
    DWORD t = tointeger(L, 1) * TICKS_PER_SECOND;
    for (int i = 0; i < SENDERS; i++)
    {
        struct sender *e = &room->senders->all[i];
        e->seen -= t; e->own -= t; e->many -= t;
        for (int k = 0; k < CLAIMS; k++) e->claims[k].seen -= t;
    }
    return 0;
}
/* loadstring's call goes through here first, to see that the block leaves the Lua stack alone. */
static int watched(lua_State *L, const char *text, size_t length, const char *name)
{
    int before = gettop(L), status = through(L, text, length, name);
    if (gettop(L) != before + 1) leaks++;
    return status;
}

int main(int argc, char **argv)
{
    if (argc < 8 || !(lua = LoadLibraryA(argv[1]))) { puts("cannot load liblua"); return 2; }
#define GET(v, n) v = (void *)GetProcAddress(lua, n)
    lua_State *(*newstate)(void);
    void (*openlibs)(lua_State *);
    GET(newstate, "luaL_newstate"); GET(openlibs, "luaL_openlibs"); GET(loadbuffer, "luaL_loadbuffer");
    GET(vpcall, "lua_vpcall"); GET(tolstring, "lua_tolstring"); GET(pushlstring, "lua_pushlstring");
    GET(pushcclosure, "lua_pushcclosure"); GET(pushinteger, "lua_pushinteger"); GET(tointeger, "lua_tointeger");
    GET(gettop, "lua_gettop"); GET(setfield, "lua_setfield");

    /* By address, not by name, so that the table in RoomGuard.cs is tested too. */
    static const DWORD offsets[] = {0x3320, 0x17F0, 0x11A0, 0x1BD0, 0x2750, 0x2470, 0x2330, 0x2520, 0x1CB0, 0x24D0};
    room = VirtualAlloc(0, sizeof *room, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    for (int i = 0; i < 10; i++) room->functions[i] = (BYTE *)lua + offsets[i];
    room->senders = VirtualAlloc(0, sizeof *room->senders, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    printf("struct room %u, senders at %u, struct senders %u\n", (unsigned)sizeof *room,
        (unsigned)((BYTE *)&room->senders - (BYTE *)room), (unsigned)sizeof *room->senders);
    sendercheck = (void *)block(argv[7]);
    replace((BYTE *)sendercheck, 0x5AFE0005, (DWORD)room->senders);
    replace((BYTE *)sendercheck, 0x5AFE0006, (DWORD)game_receives);
    room->script = read_file(argv[3], &room->script_length);
    room->flags = 7;
    strcpy(room->name, "=MiniLauncher");
    BYTE *entry = block(argv[2]);
    replace(entry, 0x5AFE0004, (DWORD)room);
    if (*argv[5] != '-')
    {
        BYTE *code = block(argv[5]);
        replace(code, 0x5AFE0001, (DWORD)entry);
        replace(code, 0x5AFE0002, (DWORD)VirtualAlloc(0, 12 + 16 * 128 * 1024, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
        replace(code, 0x5AFE0003, (DWORD)calloc(8, 1));
        entry = code;
    }
    through = (void *)entry;
    BYTE *site = (BYTE *)lua + 0x41C8;
    DWORD old;
    VirtualProtect(site, 5, PAGE_EXECUTE_READWRITE, &old);
    *(LONG *)(site + 1) = (LONG)watched - (LONG)(site + 5);

    lua_State *L = newstate();
    openlibs(L);
    pushcclosure(L, set_flags, 0); setfield(L, GLOBALS, "flags");
    pushcclosure(L, events, 0); setfield(L, GLOBALS, "events");
    pushcclosure(L, is_started, 0); setfield(L, GLOBALS, "started");
    pushcclosure(L, receive, 0); setfield(L, GLOBALS, "receive");
    pushcclosure(L, later, 0); setfield(L, GLOBALS, "later");
    pushlstring(L, argv[6], strlen(argv[6])); setfield(L, GLOBALS, "GAME");
    DWORD n;
    char *test = read_file(argv[4], &n);
    if (loadbuffer(L, test, n, "=test.lua") || vpcall(L, 0, 0, 0, 0)) { printf("FAIL: %s\n", tolstring(L, -1, 0)); return 1; }
    if (leaks) { printf("FAIL: %d calls left something on the Lua stack\n", leaks); return 1; }
    return 0;
}
