#include <pthread.h>

static volatile int *volatile target;

__attribute__((noinline)) void fault_write(void) {
    *target = 1;
}

#ifdef __ANDROID__
#include <android/set_abort_message.h>
#include <stdlib.h>

__attribute__((noinline)) void fault_abort(void) {
    android_set_abort_message("player probe");
    abort();
}

// Keep two callers even in an optimized worker with no managed stack.
__attribute__((noinline)) static void fault_b(void) { fault_write(); __asm__ volatile(""); }
__attribute__((noinline)) static void fault_a(void) { fault_b(); __asm__ volatile(""); }
#endif

static void *worker(void *arg) {
#ifdef __ANDROID__
    fault_a();
#else
    fault_write();
#endif
    return arg;
}

void fault_worker(void) {
    pthread_t thread;
    if (!pthread_create(&thread, NULL, worker, NULL)) pthread_join(thread, NULL);
}

__attribute__((noinline)) int fault_stack(int depth) {
    volatile char pad[4096];
    pad[depth & 4095] = 1;
    return depth ? fault_stack(depth - 1) + pad[depth & 4095] : 0;
}

#ifndef __ANDROID__
#include <TargetConditionals.h>
#endif
#if TARGET_OS_IOS
#include <signal.h>
#include <stdio.h>

// Observe dispositions without installing a test handler.
void fault_handlers(int installed) {
    const int signals[] = {SIGSEGV, SIGBUS, SIGILL, SIGFPE, SIGTRAP, SIGABRT, SIGSYS};
    static struct sigaction before[sizeof signals / sizeof *signals];
    printf("Handlers %s:", installed ? "after" : "before");
    for (size_t i = 0; i < sizeof signals / sizeof *signals; i++) {
        struct sigaction action;
        if (sigaction(signals[i], NULL, &action)) continue;
        if (!installed) before[i] = action;
        printf(" %d=%s", signals[i], action.sa_handler == SIG_DFL ? "default" :
               action.sa_handler == SIG_IGN ? "ignored" :
               (action.sa_flags & SA_ONSTACK) ? "custom-onstack" : "custom");
        if (installed && before[i].sa_handler != action.sa_handler) printf("(changed)");
    }
    puts("");
    fflush(stdout);
}
#endif
