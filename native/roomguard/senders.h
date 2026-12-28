/* What sendercheck.c notes and roomguard.c reads. Both run on the game's own thread. Size as in RoomGuard.cs. */
typedef unsigned int u32;
typedef unsigned char u8;

#define TICKS_ADDRESS 0x7FFE0320 /* KUSER_SHARED_DATA.TickCount, 64 a second */
#define TICKS_PER_SECOND 64
#define RECENT (10 * TICKS_PER_SECOND)

#define SENDERS 64
#define CLAIMS 16
struct claim { u32 used, id, seen; };
struct sender
{
    u32 used, real, seen;     /* the ID the connection is named after */
    u32 own_used, own;        /* when it last sent under that ID */
    u32 many_used, many;      /* when it last used more other IDs than fit here */
    struct claim claims[CLAIMS];
};
struct senders
{
    u32 total;
    struct sender all[SENDERS];
};
