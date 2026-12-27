/*
 * Runs inside the game, in front of luaL_loadbuffer (32-bit, liblua.dll, Lua 5.1). It checks nothing itself: the first
 * calls that come through it are used to run roomguard.lua once, on the game's own thread and in the game's own Lua
 * state. That script puts the filters in place and talks to the launcher through bridge().
 *
 * Built like loadguard.c: one position-independent block, no globals, no literals, no library calls. The launcher
 * replaces the marker with the address of a struct room it has filled in.
 */
typedef unsigned int u32;
typedef unsigned char u8;

/* Keep in step with RoomGuard.cs. The launcher writes everything down to "flags"; it may change flags at any time. */
#define SLOTS 64
#define SLOT_TEXT 248
struct slot { volatile u32 number; u32 length; u8 text[SLOT_TEXT]; };
struct room
{
    int(__cdecl *loadbuffer)(void *L, const char *text, u32 length, const char *name);
    int(__cdecl *gettop)(void *L);
    int(__cdecl *checkstack)(void *L, int extra);
    void(__cdecl *pushcclosure)(void *L, void *function, int upvalues);
    int(__cdecl *vpcall)(void *L, int arguments, int results, int handler, void *context);
    int(__cdecl *toboolean)(void *L, int index);
    void(__cdecl *settop)(void *L, int index);
    const char *(__cdecl *tolstring)(void *L, int index, u32 *length);
    void(__cdecl *pushinteger)(void *L, int value);
    const char *script;
    u32 script_length;
    volatile u32 flags;
    volatile u32 started;  /* roomguard.lua is running; it is not started again */
    volatile u32 busy;
    volatile u32 last;     /* when it was last tried, in system ticks */
    volatile u32 total;    /* messages written to slots */
    char name[16];
    struct slot slots[SLOTS];
};

#define ROOM_ADDRESS 0x5AFE0004
#define TICKS_ADDRESS 0x7FFE0320 /* KUSER_SHARED_DATA.TickCount, 64 a second */
#define TICKS_PER_SECOND 64

static struct room *room(void);
static void start(struct room *r, void *L);
static int __cdecl bridge(void *L);

int __cdecl roomguard(void *L, const char *text, u32 length, const char *name)
{
    struct room *r = room();
    const volatile u32 *ticks;
    __asm__ volatile("movl %1, %0" : "=r"(ticks) : "i"(TICKS_ADDRESS));
    if (!r->started && *ticks - r->last >= TICKS_PER_SECOND && !__sync_lock_test_and_set(&r->busy, 1))
    {
        r->last = *ticks;
        start(r, L);
        __sync_lock_release(&r->busy);
    }
    return r->loadbuffer(L, text, length, name);
}

/* Leaves the Lua stack as it was, whatever the script does. The script answers false while the game is not ready. */
static void start(struct room *r, void *L)
{
    void *function;
    if (!r->checkstack(L, 8)) return;
    int top = r->gettop(L);
    if (!r->loadbuffer(L, r->script, r->script_length, r->name))
    {
        /* The address of bridge, wherever the block was put. */
        __asm__ volatile("call 1f\n1: popl %0\n\taddl $(_bridge - 1b), %0" : "=r"(function));
        r->pushcclosure(L, function, 0);
        if (!r->vpcall(L, 1, 1, 0, 0) && r->toboolean(L, -1)) r->started = 1;
    }
    r->settop(L, top);
}

/* bridge(text) hands the launcher one line; every call answers which filters are on. */
__attribute__((used)) static int __cdecl bridge(void *L)
{
    struct room *r = room();
    u32 length = 0;
    const char *text = r->gettop(L) > 0 ? r->tolstring(L, 1, &length) : 0;
    if (text)
    {
        u32 number = (u32)__sync_add_and_fetch(&r->total, 1);
        struct slot *slot = &r->slots[(number - 1) % SLOTS];
        slot->number = 0;
        if (length > SLOT_TEXT) length = SLOT_TEXT;
        slot->length = length;
        for (u32 i = 0; i < length; i++) *(volatile u8 *)&slot->text[i] = (u8)text[i];
        slot->number = number;
    }
    r->pushinteger(L, (int)r->flags);
    return 1;
}

__attribute__((noinline)) static struct room *room(void)
{
    struct room *r;
    __asm__ volatile("movl %1, %0" : "=r"(r) : "i"(ROOM_ADDRESS));
    return r;
}
