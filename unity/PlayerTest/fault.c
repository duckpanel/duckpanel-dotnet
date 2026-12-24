#include <pthread.h>

static volatile int *volatile target;

__attribute__((noinline)) void fault_write(void) {
    *target = 1;
}

static void *worker(void *arg) {
    fault_write();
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
