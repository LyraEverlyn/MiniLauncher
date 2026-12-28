/*
 * Runs inside the game, in front of UDPConnection::onProcessMsg (32-bit, libSandBoxEngine.dll), which handles every
 * packet the room's host receives. It only watches: each packet goes on to the game unchanged.
 *
 * The game believes the Mini ID a packet carries, which the sending game wrote there itself. RakNet knows which
 * connection it really came over, and a player's connection is named after their Mini ID. This notes both for the room
 * tasks, so that origin() in roomguard.c can tell who really sent a command.
 *
 * Built like loadguard.c: one position-independent block, no globals, no literals, no library calls. The launcher
 * replaces the markers with the address of a struct senders and of onProcessMsg.
 */
#include "senders.h"

#define SENDERS_ADDRESS 0x5AFE0005
#define REAL_ADDRESS 0x5AFE0006

/* RakNet's Packet, as far as it is used here. */
struct packet
{
    u8 address[0x18];
    u32 guid[2];
    u8 more[8];
    u32 length;
    u32 bits;
    const u8 *data;
};

#define FIRST_GAME_MESSAGE 0x86
#define SSTASK_TO_HOST 0x178A

static void note(struct senders *s, u32 real, u32 claimed, u32 now);

void __attribute__((thiscall)) sendercheck(void *connection, struct packet *p)
{
    void(__attribute__((thiscall)) * real)(void *, struct packet *);
    struct senders *s;
    const volatile u32 *ticks;
    __asm__ volatile("movl %1, %0" : "=r"(real) : "i"(REAL_ADDRESS));
    __asm__ volatile("movl %1, %0" : "=r"(s) : "i"(SENDERS_ADDRESS));
    __asm__ volatile("movl %1, %0" : "=r"(ticks) : "i"(TICKS_ADDRESS));

    /* One byte for the kind of message, the sender and the receiver (highest byte first), the game's message code. */
    const u8 *d = p->data;
    if (p->length >= 11 && d[0] >= FIRST_GAME_MESSAGE && (d[9] | d[10] << 8) == SSTASK_TO_HOST)
        note(s, p->guid[0] ^ p->guid[1], (u32)d[1] << 24 | d[2] << 16 | d[3] << 8 | d[4], *ticks);
    real(connection, p);
}

/* One entry for each connection: how many IDs one sender makes up must not push out what is known of the others. */
static void note(struct senders *s, u32 real, u32 claimed, u32 now)
{
    struct sender *e = 0, *oldest = s->all;
    for (int i = 0; i < SENDERS && !e; i++)
    {
        if (s->all[i].used && s->all[i].real == real) e = &s->all[i];
        else if (!s->all[i].used) { if (oldest->used) oldest = &s->all[i]; }
        else if (oldest->used && now - s->all[i].seen > now - oldest->seen) oldest = &s->all[i];
    }
    if (!e)
    {
        e = oldest;
        e->used = 0;
        for (int i = 0; i < CLAIMS; i++) *(volatile u32 *)&e->claims[i].used = 0;
        e->own_used = e->many_used = 0;
        e->real = real;
        e->used = 1;
    }
    e->seen = now;
    s->total++;
    if (claimed == real)
    {
        e->own = now;
        e->own_used = 1;
        return;
    }
    struct claim *free = 0;
    for (int i = 0; i < CLAIMS; i++)
    {
        struct claim *c = &e->claims[i];
        if (c->used && c->id == claimed) { c->seen = now; return; }
        if (!free && (!c->used || now - c->seen > RECENT)) free = c;
    }
    if (!free)
    {
        e->many = now;
        e->many_used = 1;
        return;
    }
    free->id = claimed;
    free->seen = now;
    free->used = 1;
}
