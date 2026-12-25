#if defined(__APPLE__)
#include <dlfcn.h>
#include <fcntl.h>
#include <mach/mach.h>
#include <mach-o/dyld.h>
#include <pthread.h>
#include <signal.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdint.h>
#include <string.h>
#include <sys/sysctl.h>
#include <time.h>
#include <unistd.h>

#ifdef DP_TEST
atomic_int dp_waiting;
int dp_fault, dp_fail_state, dp_traced;
#endif

enum { MAX_IMAGES = 2048, MAX_MODULES = 50, MAX_FRAMES = 100, MAX_CONTEXT = 12288 };
typedef struct {
    uintptr_t base, end;
    char uuid[33], name[64];
    bool app;
} Image;

static Image images[MAX_IMAGES];
static atomic_uint image_count;
static char bundle[4096];
static pthread_once_t once = PTHREAD_ONCE_INIT;

static bool in_app(const char *path, const char *name, const struct mach_header *header) {
    if (!bundle[0]) return header == _dyld_get_image_header(0);
    if (strncmp(path, bundle, strlen(bundle))) return false;
    const char *excluded[] = {"UnityPlayer.dylib", "libmonobdwgc-2.0.dylib", "libmono-native.dylib",
                              "libMonoPosixHelper.dylib", "libduckpanel.dylib"};
    for (unsigned i = 0; i < sizeof excluded / sizeof *excluded; i++)
        if (!strcmp(name, excluded[i])) return false;
    return true;
}

static const char digits[] = "0123456789abcdef";

// dyld serializes add callbacks. Publish only complete, immutable entries.
static void add_image(const struct mach_header *header, intptr_t slide) {
    unsigned n = image_count;
    Dl_info info;
    if (n == MAX_IMAGES || header->magic != MH_MAGIC_64 || !dladdr(header, &info) || !info.dli_fname) return;
    Image *im = &images[n];
    const struct load_command *cmd = (const void *)((const struct mach_header_64 *)header + 1);
    for (unsigned i = 0; i < header->ncmds; i++) {
        if (cmd->cmd == LC_SEGMENT_64) {
            const struct segment_command_64 *seg = (const void *)cmd;
            if (!strcmp(seg->segname, "__TEXT")) im->end = slide + seg->vmaddr + seg->vmsize;
        } else if (cmd->cmd == LC_UUID) {
            const unsigned char *id = ((const struct uuid_command *)cmd)->uuid;
            for (int j = 0; j < 16; j++) {
                im->uuid[j*2] = digits[id[j] >> 4];
                im->uuid[j*2+1] = digits[id[j] & 15];
            }
        }
        cmd = (const void *)((const char *)cmd + cmd->cmdsize);
    }
    im->base = (uintptr_t)header;
    if (im->end <= im->base || !im->uuid[0]) {
        *im = (Image){0};
        return;
    }
    const char *name = strrchr(info.dli_fname, '/');
    name = name ? name + 1 : info.dli_fname;
    im->app = in_app(info.dli_fname, name, header);
    for (unsigned i = 0; i < sizeof im->name - 1 && name[i]; i++)
        im->name[i] = name[i] < ' ' || name[i] == '\\' ? '_' : name[i];
    image_count = n + 1;
}

static void init_images(void) {
    uint32_t size = sizeof bundle;
    if (_NSGetExecutablePath(bundle, &size)) bundle[0] = 0;
    char *end = strstr(bundle, ".app/");
    if (end) end[5] = 0;
    else bundle[0] = 0;
    _dyld_register_func_for_add_image(add_image);
}

typedef struct { uintptr_t low, high; } Bounds;
typedef struct { uintptr_t pc[MAX_FRAMES]; int count; } Stack;

static Bounds bounds(pthread_t thread) {
    uintptr_t high = (uintptr_t)pthread_get_stackaddr_np(thread);
    return (Bounds){high - pthread_get_stacksize_np(thread), high};
}

#ifdef __arm64__
#define ARCH "arm64"
#define STATE ARM_THREAD_STATE64
#define COUNT ARM_THREAD_STATE64_COUNT
typedef arm_thread_state64_t Registers;
#define PC(r) arm_thread_state64_get_pc(r)
#define FP(r) arm_thread_state64_get_fp(r)
#else
#define ARCH "x86_64"
#define STATE x86_THREAD_STATE64
#define COUNT x86_THREAD_STATE64_COUNT
typedef x86_thread_state64_t Registers;
#define PC(r) ((r).__rip)
#define FP(r) ((r).__rbp)
#endif

static void walk(Stack *s, Bounds range, Registers r) {
    uintptr_t fp = FP(r);
    s->count = 0;
    s->pc[s->count++] = PC(r);
#ifdef __arm64__
    uintptr_t lr = arm_thread_state64_get_lr(r);
    if (lr) s->pc[s->count++] = lr;
#endif
    while (s->count < MAX_FRAMES && fp >= range.low && fp < range.high &&
           range.high - fp >= 2 * sizeof(uintptr_t) && !(fp & 15)) {
        const uintptr_t *frame = (const uintptr_t *)fp;
        uintptr_t ret = frame[1];
#ifdef __arm64__
        ret &= 0x0000ffffffffffffULL;
#endif
        if (!ret) break;
        if (ret != s->pc[s->count-1] || s->count > 2) s->pc[s->count++] = ret;
        range.low = fp + 2 * sizeof(uintptr_t);
        fp = frame[0];
    }
}

typedef struct { char *data; int len, cap; } Buffer;
static void put(Buffer *b, char ch) {
    if (b->len < b->cap) b->data[b->len++] = ch;
}
static void append(Buffer *b, const char *str) {
    while (*str) put(b, *str++);
}
static void number(Buffer *b, uint64_t value, unsigned radix) {
    char tmp[24];
    int n = 0;
    do {
        tmp[n++] = digits[value % radix];
        value /= radix;
    } while (value);
    while (n) put(b, tmp[--n]);
}

typedef struct {
    char *(*name)(void *);
    void (*release)(void *);
} Mono;

static void frames(Buffer *b, Stack *s, Mono mono) {
    Image *used[MAX_MODULES];
    int count = 0;
    unsigned n = image_count;
    for (int i = 0; i < s->count; i++) {
        uintptr_t addr = s->pc[i];
        unsigned j = 0;
        while (j < n && (addr < images[j].base || addr >= images[j].end)) j++;
        if (j == n) {
            if (!mono.name || !mono.release) continue;
            char *name = mono.name((void *)addr);
            if (name) {
                size_t len = strcspn(name, "\r\n[/\\");
                if (len && len <= 1024) {
                    append(b, "text 1 ");
                    for (size_t k = 0; k < len; k++) put(b, name[k]);
                    put(b, '\n');
                }
                mono.release(name);
            }
            continue;
        }
        int k = 0;
        while (k < count && used[k] != &images[j]) k++;
        if (k == MAX_MODULES) continue;
        if (k == count) used[count++] = &images[j];
        append(b, "frame 0x");
        number(b, addr, 16);
        put(b, ' ');
        number(b, k, 10);
        put(b, '\n');
    }
    for (int i = 0; i < count; i++) {
        Image *im = used[i];
        append(b, "module ");
        number(b, i, 10);
        append(b, " 0x");
        number(b, im->base, 16);
        put(b, ' ');
        append(b, im->uuid);
        append(b, " " ARCH " ");
        append(b, im->app ? "1 " : "0 ");
        append(b, im->name);
        put(b, '\n');
    }
    append(b, "end\n");
}

static struct {
    atomic_int len;
    atomic_uchar bytes[MAX_CONTEXT];
} contexts[2];
static atomic_uint sequence;

void dp_set_context(const unsigned char *json, int len) {
    if (!json || len < 0 || len > MAX_CONTEXT) len = 0;
    unsigned next = sequence + 1;
    for (int i = 0; i < len; i++)
        atomic_store_explicit(&contexts[next & 1].bytes[i], json[i], memory_order_relaxed);
    contexts[next & 1].len = len;
    sequence = next;
}

static void context(Buffer *b) {
    append(b, "\ncontext ");
    int start = b->len;
    unsigned seq = sequence;
    int len = contexts[seq & 1].len;
    number(b, len, 10);
    put(b, '\n');
    for (int i = 0; i < len; i++)
        put(b, atomic_load_explicit(&contexts[seq & 1].bytes[i], memory_order_relaxed));
    if (sequence != seq) {
        b->len = start;
        append(b, "0\n");
    }
    put(b, '\n');
}

static const int signals[] = {SIGSEGV, SIGBUS, SIGILL, SIGFPE, SIGTRAP, SIGABRT, SIGSYS};
enum { SIGNALS = sizeof signals / sizeof *signals };
static struct sigaction prior[NSIG];
static atomic_int file = -1;
static _Atomic(pthread_t) crashing;
static char data[32768];
static void handle(int, siginfo_t *, void *);

static void restore(int count) {
    for (int i = 0; i < count; i++) {
        int sig = signals[i];
        struct sigaction current;
        if (!sigaction(sig, NULL, &current) && current.sa_sigaction == handle)
            sigaction(sig, &prior[sig], NULL);
    }
}

static void capture(int fd, int sig, siginfo_t *info, Registers r) {
    Buffer b = {data, 0, sizeof data};
    struct timespec now;
    clock_gettime(CLOCK_REALTIME, &now);
    append(&b, "duckpanel-native 1\nsignal ");
    number(&b, sig, 10);
    append(&b, "\ncode ");
    int64_t code = info ? info->si_code : 0;
    if (code < 0) put(&b, '-');
    number(&b, code < 0 ? -code : code, 10);
    append(&b, "\ntime ");
    number(&b, now.tv_sec * 1000 + now.tv_nsec / 1000000, 10);
    context(&b);
    lseek(fd, 0, SEEK_SET);
    write(fd, data, b.len);
    ftruncate(fd, b.len);
#ifdef DP_TEST
    if (dp_fault) *(volatile int *)0 = 1;
#endif
    int start = b.len;
    Stack stack;
    walk(&stack, bounds(pthread_self()), r);
    frames(&b, &stack, (Mono){0});
    write(fd, data + start, b.len - start);
}

static void handle(int sig, siginfo_t *info, void *ctx) {
    pthread_t self = pthread_self(), owner;
    bool first;
    for (int waited = 0; ; waited++) {
        owner = NULL;
        first = atomic_compare_exchange_strong(&crashing, &owner, self);
        if (first) break;
        if (owner == self) goto restore_all;
        if (waited == 2000) break;
#ifdef DP_TEST
        dp_waiting = 1;
#endif
        // A chained handler may recover and release the gate.
        nanosleep(&(struct timespec){.tv_nsec = 1000000}, NULL);
    }
    ucontext_t *u = ctx;
    uintptr_t pc = PC(u->uc_mcontext->__ss);
    int fd = file;
    if (first && fd >= 0) capture(fd, sig, info, u->uc_mcontext->__ss);
    struct sigaction *old = &prior[sig];
    if (old->sa_handler != SIG_DFL && old->sa_handler != SIG_IGN) {
        if (old->sa_flags & SA_SIGINFO) old->sa_sigaction(sig, info, ctx);
        else old->sa_handler(sig);
        if (PC(u->uc_mcontext->__ss) != pc) {
            if (first) {
                if (fd >= 0) write(fd, "void\n", 5);
                crashing = NULL;
            }
            return;
        }
    }
restore_all:
    for (int i = 0; i < SIGNALS; i++)
        sigaction(signals[i], &prior[signals[i]], NULL);
}

int dp_install(const char *path) {
    if (file >= 0) return 1;
    if (!path) return 0;
    int fd = open(path, O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC | O_NOFOLLOW, 0600);
    if (fd < 0) return 0;
    static char memory[65536];
    stack_t old, alt = {.ss_sp = memory, .ss_size = sizeof memory};
    if (pthread_once(&once, init_images) || sigaltstack(NULL, &old) ||
        ((old.ss_flags & SS_DISABLE) && sigaltstack(&alt, NULL))) {
        close(fd);
        return 0;
    }
    crashing = NULL;
    file = fd;
    struct sigaction sa = {.sa_sigaction = handle, .sa_flags = SA_SIGINFO | SA_ONSTACK | SA_NODEFER};
    for (int i = 0; i < SIGNALS; i++) {
        int sig = signals[i];
        if (sigaction(sig, NULL, &prior[sig]) || sigaction(sig, &sa, NULL)) {
            restore(i);
            file = -1;
            close(fd);
            if (old.ss_flags & SS_DISABLE) sigaltstack(&old, NULL);
            return 0;
        }
    }
    return 1;
}

void dp_uninstall(void) {
    if (file < 0) return;
    restore(SIGNALS);
    close(atomic_exchange(&file, -1));
    dp_set_context(NULL, 0);
}

static _Atomic(thread_t) main_port;
static Bounds main_bounds;

void dp_set_main(void) {
    main_bounds = bounds(pthread_self());
    main_port = pthread_mach_thread_np(pthread_self());
}

int dp_sample_main(char *out, int cap) {
    thread_t port = main_port;
    if (!port || !out || cap <= 0 || port == pthread_mach_thread_np(pthread_self())) return 0;
    int mib[] = {CTL_KERN, KERN_PROC, KERN_PROC_PID, getpid()};
    struct kinfo_proc proc;
    size_t size = sizeof proc;
    if (sysctl(mib, 4, &proc, &size, NULL, 0) || size != sizeof proc) return 0;
#ifdef DP_TEST
    if (dp_traced) proc.kp_proc.p_flag |= P_TRACED;
#endif
    if (proc.kp_proc.p_flag & P_TRACED) return 0;
    static Stack stack;
    Registers r;
    mach_msg_type_number_t count = COUNT;
    if (thread_suspend(port)) return 0;
    kern_return_t result = thread_get_state(port, STATE, (thread_state_t)&r, &count);
#ifdef DP_TEST
    if (dp_fail_state) result = KERN_FAILURE;
#endif
    if (!result) walk(&stack, main_bounds, r);
    if (thread_resume(port) || result) return 0;
    Mono mono = {dlsym(RTLD_DEFAULT, "mono_pmip"), dlsym(RTLD_DEFAULT, "mono_free")};
    Buffer b = {out, 0, cap};
    append(&b, "duckpanel-native 1\n");
    frames(&b, &stack, mono);
    return b.len < cap ? b.len : 0;
}
#elif defined(__ANDROID__)
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdatomic.h>
#include <stdint.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <time.h>
#include <ucontext.h>
#include <unistd.h>

// Everything the handler calls is async-signal-safe: no allocation, no locks, no stdio.
static const int signals[] = {SIGSEGV, SIGBUS, SIGFPE, SIGILL, SIGABRT, SIGTRAP, SIGSYS};
#define COUNT (sizeof(signals) / sizeof(signals[0]))
static struct sigaction previous[NSIG], default_action;
// held: our handler went in for the signal. covered: at uninstall a later handler sat on ours
// and may still chain to it, so a reinstall leaves that handler and previous[] in place.
static unsigned char held[NSIG], covered[NSIG];
static int fd = -1, channel[2] = {-1, -1};
static _Thread_local unsigned char alt[64 * 1024];
static _Thread_local stack_t old_stack;
static _Thread_local int installed_stack;

static atomic_int owner, finished;
static atomic_uint sequence;
static struct context {
    atomic_uint length;
    atomic_uchar bytes[12 * 1024];
} contexts[2];
_Static_assert(ATOMIC_INT_LOCK_FREE == 2 && ATOMIC_CHAR_LOCK_FREE == 2, "lock-free handler");
static char record[32 * 1024], maps[4096];
#ifdef DP_TEST
int dp_fault;
#endif

// Removes arm64 pointer authentication bits. xpaclri is a NOP on CPUs without them and keeps
// the top byte, which can carry a tag. User code addresses never set it, so it is cleared.
static inline uintptr_t strip(uintptr_t value) {
#ifdef __aarch64__
    register uintptr_t x30 __asm__("x30") = value;
    __asm__("hint #7" : "+r"(x30));
    return x30 & ~(0xffull << 56);
#else
    return value;
#endif
}

#ifdef DP_TEST
uintptr_t dp_strip(uintptr_t value) {
    return strip(value);
}
#endif

static char *literal(char *p, const char *s) {
    while (*s) *p++ = *s++;
    return p;
}

static char *number(char *p, uint64_t n, unsigned base) {
    char digits[20];
    unsigned i = 0;
    do {
        digits[i++] = "0123456789abcdef"[n % base];
        n /= base;
    } while (n);
    while (i) *p++ = digits[--i];
    return p;
}

static char *field(char *p, const char *key, int64_t value) {
    p = literal(p, key);
    if (value < 0) *p++ = '-';
    p = number(p, value < 0 ? 0 - (uint64_t)value : (uint64_t)value, 10);
    *p++ = '\n';
    return p;
}

static char *address(char *p, const char *key, uintptr_t value) {
    p = number(literal(p, key), value, 16);
    *p++ = '\n';
    return p;
}

static char *context(char *p) {
    unsigned seq = atomic_load(&sequence);
    struct context *c = &contexts[seq & 1];
    unsigned n = atomic_load(&c->length);
    if (n > sizeof(c->bytes)) n = 0;
    char *end = field(p, "context ", n);
    for (unsigned i = 0; i < n; ++i) *end++ = atomic_load_explicit(&c->bytes[i], memory_order_relaxed);
    atomic_thread_fence(memory_order_acquire);
    if (seq != atomic_load(&sequence)) end = field(p, "context ", 0);
    *end++ = '\n';
    return end;
}

#if !defined(__x86_64__) && !defined(__i386__)
#define MAX_FRAMES 100
// Walks the frame records from fp into out, at most MAX_FRAMES. Clang saves {previous fp, lr}
// at x29 on arm64 and r11 in ARM mode. The pipe turns a bad pointer into EFAULT instead of a
// fault. Async-signal-safe.
static unsigned walk(uintptr_t *out, const int *pipe, uintptr_t pc, uintptr_t lr, uintptr_t fp, uintptr_t sp) {
    unsigned count = 0;
    out[count++] = pc;
    while (count < MAX_FRAMES && fp >= sp && fp - sp < (1u << 20) && fp % sizeof(uintptr_t) == 0) {
        uintptr_t pair[2];
        if (write(pipe[1], (void *)fp, sizeof(pair)) != sizeof(pair) ||
            read(pipe[0], pair, sizeof(pair)) != sizeof(pair)) break;
        pair[1] = strip(pair[1]);
        if (lr && lr != pair[1]) out[count++] = lr;
        lr = 0;
        if (!pair[1] || count == MAX_FRAMES) break;
        out[count++] = pair[1];
        if (pair[0] <= fp) break;
        fp = pair[0];
    }
    if (lr) out[count++] = lr;
    return count;
}
#endif

static char *frames(char *p, mcontext_t *m) {
#if defined(__x86_64__)
    return address(p, "frame 0x", strip(m->gregs[REG_RIP]));
#elif defined(__i386__)
    return address(p, "frame 0x", strip(m->gregs[REG_EIP]));
#else
    uintptr_t found[MAX_FRAMES];
#ifdef __aarch64__
    unsigned count = walk(found, channel, strip(m->pc), strip(m->regs[30]), m->regs[29], m->sp);
#else
    unsigned count = walk(found, channel, m->arm_pc, m->arm_lr, m->arm_fp, m->arm_sp);
#endif
    for (unsigned i = 0; i < count; ++i) p = address(p, "frame 0x", found[i]);
    return p;
#endif
}

static void capture(int pid, int tid, int sig, siginfo_t *info, ucontext_t *uc) {
    struct timespec now = {0};
    clock_gettime(CLOCK_REALTIME, &now);
    char *p = literal(record, "duckpanel-native 1\n");
    p = field(p, "pid ", pid);
    p = field(p, "tid ", tid);
    p = field(p, "signal ", sig);
    p = field(p, "code ", info->si_code);
    p = address(p, "fault 0x", (uintptr_t)info->si_addr);
    p = field(p, "time ", (int64_t)now.tv_sec * 1000 + now.tv_nsec / 1000000);
    p = context(p);
    // The fixed fields reach the file before the walk can fault.
    write(fd, record, p - record);
#ifdef DP_TEST
    if (dp_fault) *(volatile int *)0 = 1;
#endif
    char *start = p;
    p = literal(frames(p, &uc->uc_mcontext), "frames-end\n");
    write(fd, start, p - start);
    int input = open("/proc/self/maps", O_RDONLY | O_CLOEXEC);
    if (input < 0) return;
    write(fd, "maps\n", 5);
    size_t left = 4 * 1024 * 1024;
    while (left) {
        ssize_t n = read(input, maps, left < sizeof(maps) ? left : sizeof(maps));
        if (n <= 0 || write(fd, maps, n) != n) break;
        left -= n;
    }
    close(input);
    write(fd, "maps-end\n", 9);
}

static void handler(int sig, siginfo_t *info, void *uc) {
    int tid = syscall(SYS_gettid), pid = syscall(SYS_getpid), expected = 0;
    if (atomic_compare_exchange_strong(&owner, &expected, tid)) {
        if (fd >= 0) capture(pid, tid, sig, info, uc);
        atomic_store(&finished, 1);
    } else if (expected == tid) {
        // A handler that chains back to us on this thread: calling previous again could loop.
        goto reraise;
    } else {
        const struct timespec pause = {0, 100000000};
        for (int i = 0; i < 10 && !atomic_load(&finished); ++i) nanosleep(&pause, NULL);
    }
    for (unsigned i = 0; i < COUNT; ++i) sigaction(signals[i], &previous[signals[i]], NULL);
    struct sigaction *old = &previous[sig];
    if (old->sa_handler != SIG_DFL && old->sa_handler != SIG_IGN) {
        if (old->sa_flags & SA_SIGINFO) old->sa_sigaction(sig, info, uc);
        else old->sa_handler(sig);
    }
reraise:
    sigaction(sig, &default_action, NULL);
    syscall(SYS_rt_tgsigqueueinfo, pid, tid, sig, info);
}

void dp_set_context(const unsigned char *json, int len) {
    unsigned next = atomic_load(&sequence) + 1;
    struct context *c = &contexts[next & 1];
    if (!json || len < 0 || (unsigned)len > sizeof(c->bytes)) len = 0;
    atomic_thread_fence(memory_order_release);
    for (int i = 0; i < len; ++i) atomic_store_explicit(&c->bytes[i], json[i], memory_order_relaxed);
    atomic_store(&c->length, len);
    atomic_store(&sequence, next);
}

#ifdef __aarch64__
static void urge_install(void), urge_release(void);
#endif

static void release(void) {
#ifdef __aarch64__
    urge_release();
#endif
    for (unsigned i = 0; i < COUNT; ++i) {
        int sig = signals[i];
        struct sigaction current;
        if (!held[sig] || sigaction(sig, NULL, &current)) continue;
        held[sig] = 0;
        if (current.sa_sigaction == handler) sigaction(sig, &previous[sig], NULL);
        else covered[sig] = 1;
    }
    stack_t current;
    if (installed_stack && !sigaltstack(NULL, &current) && current.ss_sp == alt &&
        !sigaltstack(&old_stack, NULL)) installed_stack = 0;
    close(channel[0]);
    close(channel[1]);
    channel[0] = channel[1] = -1;
    close(fd);
    fd = -1;
}

void dp_uninstall(void) {
    if (fd < 0) return;
    release();
    dp_set_context(NULL, 0);
}

int dp_install(const char *path) {
    if (fd >= 0) return 1;
    if (!path || pipe2(channel, O_NONBLOCK | O_CLOEXEC)) return 0;
    fd = open(path, O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC | O_NOFOLLOW, 0600);
    if (fd < 0) {
        close(channel[0]);
        close(channel[1]);
        channel[0] = channel[1] = -1;
        return 0;
    }
    atomic_store(&owner, 0);
    atomic_store(&finished, 0);
    // Bionic gives each thread its own alternate stack. Add one only to a thread without.
    stack_t current, stack = {.ss_sp = alt, .ss_size = sizeof(alt)};
    if (!installed_stack) {
        if (sigaltstack(NULL, &current)) goto fail;
        if (current.ss_flags & SS_DISABLE) {
            if (sigaltstack(&stack, &old_stack)) goto fail;
            installed_stack = 1;
        }
    }
    struct sigaction action = {.sa_sigaction = handler, .sa_flags = SA_SIGINFO | SA_ONSTACK};
    for (unsigned i = 0; i < COUNT; ++i) sigaddset(&action.sa_mask, signals[i]);
    for (unsigned i = 0; i < COUNT; ++i) {
        int sig = signals[i];
        struct sigaction old;
        if (!covered[sig]) {
            if (sigaction(sig, &action, &old)) goto fail;
            // Never our own: previous[] already holds what was under us.
            if (old.sa_sigaction != handler) previous[sig] = old;
        }
        covered[sig] = 0;
        held[sig] = 1;
    }
#ifdef __aarch64__
    urge_install();
#endif
    return 1;
fail:
    release();
    return 0;
}

#ifdef __aarch64__
// The main-thread sampler. A watchdog thread sends SIGURG to the main thread with tgkill; the
// handler there walks the interrupted stack into urge_frames. SIGURG's default action is to
// ignore it, so a stray one is harmless.
//
// urge_state is (request << 2) | phase. Phases: idle, requested (a handler may claim it), busy
// (a handler claimed it and is writing urge_frames), done (urge_frames holds the request).
// Only the handler that moves requested to busy writes urge_frames, and only a sampler that
// sees done for its own request reads them, so a late handler never writes under a reader.
enum { IDLE, REQUESTED, BUSY, DONE };
static atomic_uint urge_state;
static atomic_int urge_held, main_tid, sampling;
static struct sigaction urge_previous;
// Opened once and never closed: a handler that runs after an uninstall, or a later handler
// that chains to ours, must not write stack memory into a reused descriptor.
static int urge_pipe[2] = {-1, -1};
static uintptr_t urge_frames[MAX_FRAMES];
static unsigned urge_count;
#ifdef DP_TEST
// Stage 0: a request is pending, before tgkill; nonzero skips it. Stage 1: the handler is done,
// before the frames are copied. dp_served counts requests the handler served.
int (*dp_sampling)(int);
_Atomic int dp_served;
#endif

static void urge(int sig, siginfo_t *info, void *uc) {
    int saved = errno;
    unsigned state = atomic_load(&urge_state);
    if ((state & 3) == REQUESTED && info && info->si_code == SI_TKILL && info->si_pid == getpid() &&
        syscall(SYS_gettid) == atomic_load(&main_tid) &&
        atomic_compare_exchange_strong(&urge_state, &state, (state & ~3u) | BUSY)) {
        mcontext_t *m = &((ucontext_t *)uc)->uc_mcontext;
        urge_count = walk(urge_frames, urge_pipe, strip(m->pc), strip(m->regs[30]), m->regs[29], m->sp);
#ifdef DP_TEST
        atomic_fetch_add(&dp_served, 1);
#endif
        atomic_store(&urge_state, (state & ~3u) | DONE);
    } else if (urge_previous.sa_handler != SIG_DFL && urge_previous.sa_handler != SIG_IGN) {
        if (urge_previous.sa_flags & SA_SIGINFO) urge_previous.sa_sigaction(sig, info, uc);
        else urge_previous.sa_handler(sig);
    }
    errno = saved;
}

static int urge_ours(void) {
    struct sigaction current;
    return !sigaction(SIGURG, NULL, &current) && (current.sa_flags & SA_SIGINFO) && current.sa_sigaction == urge;
}

// Takes SIGURG only from its default or ignore action; another owner keeps it.
static void urge_install(void) {
    struct sigaction current, action = {.sa_sigaction = urge, .sa_flags = SA_SIGINFO | SA_RESTART | SA_ONSTACK};
    if (atomic_load(&urge_held) || sigaction(SIGURG, NULL, &current) ||
        (current.sa_handler != SIG_DFL && current.sa_handler != SIG_IGN)) return;
    if (urge_pipe[0] < 0 && pipe2(urge_pipe, O_NONBLOCK | O_CLOEXEC)) return;
    urge_previous = current;
    if (!sigaction(SIGURG, &action, NULL)) atomic_store(&urge_held, 1);
}

// Restores the earlier action only while ours is in place: a later owner keeps SIGURG.
static void urge_release(void) {
    if (!atomic_exchange(&urge_held, 0)) return;
    if (urge_ours()) sigaction(SIGURG, &urge_previous, NULL);
}

static int traced(void) {
    char status[4096];
    int input = open("/proc/self/status", O_RDONLY | O_CLOEXEC);
    if (input < 0) return 1;
    ssize_t n = read(input, status, sizeof(status) - 1);
    close(input);
    if (n <= 0) return 1;
    status[n] = 0;
    char *tracer = strstr(status, "\nTracerPid:");
    if (!tracer) return 1;
    tracer += 11;
    while (*tracer == ' ' || *tracer == '\t') tracer++;
    return *tracer != '0';
}

// A maps line AndroidRecord.cs keeps: six fields, a path that starts with "/" but not
// "/memfd:", and a nonzero inode.
static int wanted(const char *line, size_t length) {
    const char *p = line, *end = line + length;
    for (int field = 0; field < 4; ++field) {
        while (p < end && *p != ' ') p++;
        while (p < end && *p == ' ') p++;
    }
    int inode = 0;
    for (; p < end && *p >= '0' && *p <= '9'; p++) inode |= *p != '0';
    if (p == end || *p != ' ') return 0;
    while (p < end && *p == ' ') p++;
    return inode && p < end && *p == '/' && (end - p < 7 || memcmp(p, "/memfd:", 7));
}

// Appends the wanted lines of /proc/self/maps to out[0, cap). Returns the new length, or -1
// if they do not fit.
static int append_maps(char *out, int length, int cap) {
    int input = open("/proc/self/maps", O_RDONLY | O_CLOEXEC);
    if (input < 0) return -1;
    char chunk[4096], line[4352];
    size_t used = 0;
    int skipping = 0;
    ssize_t n;
    while ((n = read(input, chunk, sizeof(chunk))) > 0) {
        for (ssize_t i = 0; i < n; ++i) {
            if (chunk[i] != '\n') {
                // A line longer than any path can be is not one the parser wants.
                if (used < sizeof(line)) line[used++] = chunk[i];
                else skipping = 1;
                continue;
            }
            if (!skipping && wanted(line, used)) {
                if ((int)used + 1 > cap - length) {
                    close(input);
                    return -1;
                }
                memcpy(out + length, line, used);
                length += used;
                out[length++] = '\n';
            }
            used = 0;
            skipping = 0;
        }
    }
    close(input);
    return n < 0 ? -1 : length;
}

void dp_set_main(void) {
    atomic_store(&main_tid, (int)syscall(SYS_gettid));
}

static int sample_main(char *out, int cap);

// Samples the main thread from another thread: the crash record without signal, code and
// fault, with the maps the parser keeps. Returns its length, or 0 with no sample, also while
// another call samples.
int dp_sample_main(char *out, int cap) {
    if (atomic_exchange(&sampling, 1)) return 0;
    int length = sample_main(out, cap);
    atomic_store(&sampling, 0);
    return length;
}

static int sample_main(char *out, int cap) {
    int tid = atomic_load(&main_tid);
    if (!out || cap <= 0 || !atomic_load(&urge_held) || !tid || tid == syscall(SYS_gettid) || !urge_ours())
        return 0;
    if (traced()) return 0;
    unsigned state = atomic_load(&urge_state);
    // A late handler still writes the frames of a request that timed out.
    if ((state & 3) == REQUESTED || (state & 3) == BUSY) return 0;
    unsigned request = (state & ~3u) + 4;
    if (!atomic_compare_exchange_strong(&urge_state, &state, request | REQUESTED)) return 0;
    struct timespec start, now, tick = {0, 500000};
    clock_gettime(CLOCK_MONOTONIC, &start);
#ifdef DP_TEST
    if (dp_sampling && dp_sampling(0)) {
    } else
#endif
    if (syscall(SYS_tgkill, getpid(), tid, SIGURG)) {
        state = request | REQUESTED;
        atomic_compare_exchange_strong(&urge_state, &state, request | IDLE);
        return 0;
    }
    while ((state = atomic_load(&urge_state)) != (request | DONE)) {
        clock_gettime(CLOCK_MONOTONIC, &now);
        if ((now.tv_sec - start.tv_sec) * 1000000000LL + (now.tv_nsec - start.tv_nsec) > 200000000LL) {
            // Unclaimed: withdraw it. Claimed but not done: the handler finishes later.
            state = request | REQUESTED;
            atomic_compare_exchange_strong(&urge_state, &state, request | IDLE);
            return 0;
        }
        nanosleep(&tick, NULL);
    }
#ifdef DP_TEST
    if (dp_sampling) dp_sampling(1);
#endif
    uintptr_t found[MAX_FRAMES];
    unsigned count = urge_count < MAX_FRAMES ? urge_count : MAX_FRAMES;
    memcpy(found, urge_frames, count * sizeof(*found));
    state = request | DONE;
    atomic_compare_exchange_strong(&urge_state, &state, request | IDLE);

    // Header, a context of at most 12 KiB, and at most MAX_FRAMES lines of 25 bytes.
    char text[16 * 1024];
    struct timespec real = {0};
    clock_gettime(CLOCK_REALTIME, &real);
    char *p = literal(text, "duckpanel-native 1\n");
    p = field(p, "pid ", getpid());
    p = field(p, "tid ", tid);
    p = field(p, "time ", (int64_t)real.tv_sec * 1000 + real.tv_nsec / 1000000);
    p = context(p);
    for (unsigned i = 0; i < count; ++i) p = address(p, "frame 0x", found[i]);
    p = literal(literal(p, "frames-end\n"), "maps\n");
    int length = p - text;
    if (length + 9 > cap) return 0;
    memcpy(out, text, length);
    length = append_maps(out, length, cap - 9);
    if (length < 0) return 0;
    memcpy(out + length, "maps-end\n", 9);
    return length + 9;
}
#else
void dp_set_main(void) {}

int dp_sample_main(char *out, int cap) {
    (void)out;
    (void)cap;
    return 0;
}
#endif

long long dp_inode(const char *path) {
    struct stat info;
    return path && !stat(path, &info) ? (long long)info.st_ino : -1;
}
#endif
