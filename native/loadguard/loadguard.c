/*
 * Runs inside the game, between Lua's loadstring and luaL_loadbuffer (32-bit, liblua.dll, Lua 5.1).
 *
 * The game turns text received from other players into a table by running it as code: it calls
 * loadstring("do local ret =\n" .. text .. "\n\nreturn ret end") or loadstring("return " .. text). This lets
 * such a chunk through only when it is a plain data literal. Anything else gets the same answer as text
 * with a syntax error, which the game already handles. The one exception is a text the launcher supplies, which must
 * match byte for byte: the game's own fix in start_announcement.lua.
 *
 * Built into one position-independent block with no relocations: no globals, no string literals, no jump tables,
 * no library calls. The launcher replaces the three marker constants with real addresses before writing the block.
 */
typedef unsigned int u32;
typedef unsigned char u8;
typedef int(__cdecl *loadbuffer_fn)(void *L, const char *text, u32 length, const char *name);

/* Markers the launcher replaces: the address of luaL_loadbuffer, of a struct report, and of a struct known. Each must appear exactly once
   in the block, so they go through asm: the compiler would otherwise fold member offsets into them. */
#define REAL_LOADBUFFER 0x5AFE0001
#define REPORT_ADDRESS 0x5AFE0002
#define KNOWN_ADDRESS 0x5AFE0003
#define MARKER(variable, value) __asm__ volatile("movl %1, %0" : "=r"(variable) : "i"(value))

/* The launcher reads this from outside. Keep in step with LoadGuard.cs. A slot holds the whole of any config file the
   game loads this way that contains code (the largest, version2.lua, is 87 KB). */
#define SLOTS 16
#define SLOT_TEXT (128 * 1024 - 8)
struct slot { volatile u32 number; u32 length; u8 text[SLOT_TEXT]; };
struct report { volatile long checked; volatile long refused; volatile long known; struct slot slots[SLOTS]; };

/* The code that may run, wrapper included. Length 0: none. */
struct known { u32 length; u8 text[1]; };

static int is_data(const u8 *p, const u8 *end, int ret_is_local);
static int is_known(const struct known *known, const u8 *s, u32 length);

int __cdecl loadguard(void *L, const char *text, u32 length, const char *name)
{
    loadbuffer_fn real;
    struct report *report;
    struct known *known;
    MARKER(real, REAL_LOADBUFFER);
    MARKER(report, REPORT_ADDRESS);
    MARKER(known, KNOWN_ADDRESS);
    const u8 *s = (const u8 *)text;

    /* Only the two shapes the game builds around received text. "return " counts only for an unnamed chunk:
       loadstring then uses the text itself as the name. */
    int wrapped = length >= 14 && s[0] == 'd' && s[1] == 'o' && s[2] == ' ' && s[3] == 'l' && s[4] == 'o' &&
                  s[5] == 'c' && s[6] == 'a' && s[7] == 'l' && s[8] == ' ' && s[9] == 'r' && s[10] == 'e' &&
                  s[11] == 't' && (s[12] == '=' || (s[12] == ' ' && s[13] == '='));
    int returned = name == text && length >= 7 && s[0] == 'r' && s[1] == 'e' && s[2] == 't' && s[3] == 'u' &&
                   s[4] == 'r' && s[5] == 'n' && s[6] == ' ';
    if (!wrapped && !returned) return real(L, text, length, name);

    __sync_fetch_and_add(&report->checked, 1);
    /* Check only the received text, so none of the wrapper's own words need to be allowed in it. */
    const u8 *tail = s + length - 14;
    int ends = wrapped && length >= 28 && tail[0] == 'r' && tail[1] == 'e' && tail[2] == 't' && tail[3] == 'u' &&
               tail[4] == 'r' && tail[5] == 'n' && tail[6] == ' ' && tail[7] == 'r' && tail[8] == 'e' &&
               tail[9] == 't' && tail[10] == ' ' && tail[11] == 'e' && tail[12] == 'n' && tail[13] == 'd';
    if (wrapped ? ends && is_data(s + (s[12] == '=' ? 13 : 14), tail, 1) : is_data(s + 7, s + length, 0))
        return real(L, text, length, name);

    if (wrapped && is_known(known, s, length))
    {
        __sync_fetch_and_add(&report->known, 1);
        return real(L, text, length, name);
    }

    /* Text that is not even valid Lua, such as a server's "error:auth_fail", could never run: answer as Lua would and
       do not report it. This only compiles the text. What does compile is code, so it is refused; the compiled function
       stays on the stack below the error, where loadstring ignores it. */
    int status = real(L, text, length, name);
    if (status) return status;

    u32 number = (u32)__sync_add_and_fetch(&report->refused, 1);
    struct slot *slot = &report->slots[(number - 1) % SLOTS];
    slot->number = 0;
    slot->length = length;
    for (u32 i = 0; i < length && i < SLOT_TEXT; i++) *(volatile u8 *)&slot->text[i] = s[i];
    slot->number = number;

    char bad[1];
    *(volatile char *)bad = ')'; /* a genuine syntax error, so the caller gets Lua's own nil + message */
    return real(L, bad, 1, name);
}

static int is_known(const struct known *known, const u8 *s, u32 length)
{
    if (length != known->length) return 0;
    for (u32 i = 0; i < length; i++)
        if (s[i] != known->text[i]) return 0;
    return 1;
}

static int is_digit(u8 c) { return c >= '0' && c <= '9'; }
static int is_word(u8 c) { return is_digit(c) || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_'; }

/* A word that may stand as a value. ret counts once the table is complete, when it names that table: the game's
   writer adds shared parts with ret["a"]=ret["b"] after the literal. Before that it would read a global. */
static int is_value_word(const u8 *p, u32 n, int ret_known)
{
    if (n == 3 && p[0] == 'r' && p[1] == 'e' && p[2] == 't') return ret_known;
    if (n == 3 && p[0] == 'n' && p[1] == 'i' && p[2] == 'l') return 1;
    if (n == 4 && p[0] == 't' && p[1] == 'r' && p[2] == 'u' && p[3] == 'e') return 1;
    return n == 5 && p[0] == 'f' && p[1] == 'a' && p[2] == 'l' && p[3] == 's' && p[4] == 'e';
}

/* p is at '['. For a long bracket returns the first byte after its closing bracket, 0 when it never closes,
   and p itself when this is not a long bracket. */
static const u8 *skip_long(const u8 *p, const u8 *end)
{
    const u8 *q = p + 1;
    u32 level = 0;
    while (q < end && *q == '=') { q++; level++; }
    if (q >= end || *q != '[') return p;
    for (q++; q < end; q++)
    {
        if (*q != ']') continue;
        const u8 *r = q + 1;
        u32 n = 0;
        while (r < end && *r == '=') { r++; n++; }
        if (n == level && r < end && *r == ']') return r + 1;
        q = r - 1; /* r may itself be the ']' that starts the real closing bracket */
    }
    return 0;
}

static const u8 *skip_space(const u8 *p, const u8 *end)
{
    while (p < end && (*p == ' ' || (*p >= '\t' && *p <= '\r'))) p++;
    return p;
}

/*
 * Splits the text into tokens the way Lua's own lexer does and allows only what a data literal needs. There is no
 * way to call anything: no '(' or ':', and no string or '{' directly after a value (Lua's f"x" and f{x}). There is
 * no way to name anything either: a word other than ret is allowed only as a key inside braces ({name = ...}).
 */
static int is_data(const u8 *p, const u8 *end, int ret_is_local)
{
    int depth = 0;
    int after_value = 0; /* the last token could be called if a string or a table followed it */

    int ret_known = 0;
    int number = 0; /* the last token was a number */
    int string = 0; /* the last token was a string */

    for (;;)
    {
        p = skip_space(p, end);
        if (p >= end) return 1;
        u8 c = *p;
        int after_number = number, after_string = string;
        number = string = 0;

        if (c == '"' || c == '\'')
        {
            if (after_value) return 0;
            for (p++;; p++)
            {
                if (p >= end || *p == '\n' || *p == '\r') return 0;
                if (*p == c) break;
                if (*p == '\\' && ++p >= end) return 0;
            }
            p++;
            after_value = string = 1;
        }
        else if (c == '[')
        {
            const u8 *q = skip_long(p, end);
            if (!q) return 0;
            if (q == p) { p++; after_value = 0; }
            else
            {
                if (after_value) return 0;
                p = q;
                after_value = string = 1;
            }
        }
        else if (c == '.' && after_string && end - p > 2 && p[1] == '.' && p[2] != '.')
        {
            /* Joining two strings, as in the game's own question list. */
            const u8 *q = skip_space(p + 2, end);
            if (q >= end || (*q != '"' && *q != '\'')) return 0;
            p += 2;
            after_value = 0;
        }
        else if (c == '-' && p + 1 < end && p[1] == '-')
        {
            p += 2;
            const u8 *q = p < end && *p == '[' ? skip_long(p, end) : p;
            if (!q) return 0;
            if (q != p) p = q;
            else while (p < end && *p != '\n' && *p != '\r') p++;
        }
        else if (is_digit(c) || (c == '.' && p + 1 < end && is_digit(p[1])))
        {
            while (p < end && (is_digit(*p) || *p == '.')) p++;
            if (p < end && (*p == 'e' || *p == 'E'))
            {
                p++;
                if (p < end && (*p == '+' || *p == '-')) p++;
            }
            while (p < end && is_word(*p)) p++;
            after_value = number = 1;
        }
        else if (is_word(c))
        {
            const u8 *start = p;
            while (p < end && is_word(*p)) p++;
            after_value = is_value_word(start, (u32)(p - start), ret_known);
            if (!after_value)
            {
                /* Only as a key: inside braces and followed by a single '='. */
                const u8 *q = skip_space(p, end);
                if (depth == 0 || q >= end || *q != '=' || (q + 1 < end && q[1] == '=')) return 0;
            }
        }
        else if (c == '{')
        {
            if (after_value) return 0;
            depth++;
            p++;
        }
        else if (c == '}')
        {
            if (--depth < 0) return 0;
            if (depth == 0) ret_known = ret_is_local;
            p++;
            after_value = 1;
        }
        else if (c == ']') { p++; after_value = 1; }
        else if (c == '=')
        {
            if (p + 1 < end && p[1] == '=') return 0;
            p++;
            after_value = 0;
        }
        else if (c == ';' || (c == ',' && depth > 0)) { p++; after_value = 0; }
        else if (c == '-' || c == '+' || c == '*' || c == '/')
        {
            /* Numbers only (-1, 60*60). Arithmetic on anything else, such as -true, crashes this build of Lua. */
            const u8 *q = skip_space(p + 1, end);
            int number_next = q < end && (is_digit(*q) || (*q == '.' && q + 1 < end && is_digit(q[1])));
            if (!number_next || (after_value ? !after_number : c != '-')) return 0;
            p++;
            after_value = 0;
        }
        else return 0;
    }
}
