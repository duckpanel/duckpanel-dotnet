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
static int previous_size, time_start, padding;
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
    time_start = b.len;
    number(&b, now.tv_sec * 1000 + now.tv_nsec / 1000000, 10);
    context(&b);
    lseek(fd, 0, SEEK_SET);
    write(fd, data, b.len);
#ifdef DP_TEST
    if (dp_fault) *(volatile int *)0 = 1;
#endif
    int start = b.len;
    Stack stack;
    walk(&stack, bounds(pthread_self()), r);
    frames(&b, &stack, (Mono){0});
    // An earlier handled fault may be longer. Overwrite its tail without
    // truncating the file in a handler. Decimal time accepts leading spaces.
    padding = 0;
    if (b.len < previous_size) {
        int pad = padding = previous_size - b.len;
        volatile char *p = data;
        for (int i = b.len - 1; i >= time_start; i--) p[i + pad] = p[i];
        for (int i = 0; i < pad; i++) p[time_start + i] = ' ';
        b.len += pad;
        start = time_start;
        lseek(fd, start, SEEK_SET);
    }
    write(fd, data + start, b.len - start);
    previous_size = b.len;
}

static void handle(int sig, siginfo_t *info, void *ctx) {
    pthread_t self = pthread_self(), owner = NULL;
    bool first = atomic_compare_exchange_strong(&crashing, &owner, self);
    if (!first && owner != self) sleep(2);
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
                if (fd >= 0) {
                    // Reuse padding so repeated managed faults cannot grow the file.
                    int reuse = padding < 5 ? padding : 5;
                    int start = previous_size;
                    if (reuse) {
                        start = time_start + reuse;
                        lseek(fd, time_start, SEEK_SET);
                    }
                    Buffer tail = {data, previous_size, sizeof data};
                    append(&tail, "void\n");
                    write(fd, data + start, tail.len - start);
                    previous_size = tail.len - reuse;
                }
                crashing = NULL;
            }
            return;
        }
    }
    for (int i = 0; i < SIGNALS; i++)
        sigaction(signals[i], &prior[signals[i]], NULL);
}

int dp_install(const char *path) {
    if (file >= 0 || !path) return 0;
    int fd = open(path, O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC | O_NOFOLLOW, 0600);
    if (fd < 0) return 0;
    static char memory[65536];
    stack_t old, alt = {.ss_sp = memory, .ss_size = sizeof memory};
    if (pthread_once(&once, init_images) || sigaltstack(NULL, &old) ||
        ((old.ss_flags & SS_DISABLE) && sigaltstack(&alt, NULL))) {
        close(fd);
        return 0;
    }
    previous_size = 0;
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
#endif
