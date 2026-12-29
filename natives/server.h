#pragma once

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <iostream>
#include <memory>
#include <mutex>
#include <queue>
#include <shared_mutex>
#include <thread>
#include <unordered_set>
#include <vector>

#include <liburing.h>
#include <netinet/in.h>
#include <sys/socket.h>
#include <unistd.h>

#define SERVER_API __attribute__((visibility("default")))

// result >= 0: neuer client_fd | result < 0: -errno (z. B. -ECANCELED)
using AcceptCallback = void (*)(int32_t result, void *user_data);

// bytes_read > 0: gelesene Bytes | 0: EOF | < 0: -errno
using ReadCallback = void (*)(int client_fd, void *buffer, int32_t bytes_read, void *user_data);

// bytes_written >= 0: geschriebene Bytes | < 0: -errno
using WriteCallback = void (*)(int client_fd, int32_t bytes_written, void *user_data);

enum class EventType
{
    WAKE,
    ACCEPT,
    READ,
    WRITE
};

struct Request
{
    EventType type = EventType::WAKE;
    int client_fd = -1;
    void *read_buffer = nullptr;
    const void *write_buffer = nullptr;
    size_t length = 0;
    int flags = 0;
    void *user_data = nullptr;

    AcceptCallback accept_cb = nullptr;
    ReadCallback read_cb = nullptr;
    WriteCallback write_cb = nullptr;
};

class server
{
private:
    struct RingWorker
    {
        io_uring ring{};
        bool ring_initialized = false;
        int wake_fd = -1;
        uint64_t wake_buf = 0;
        Request wake_request;

        std::mutex queue_mutex;
        std::queue<Request *> pending_requests;
        std::unordered_set<Request *> in_flight;
        std::thread thread;
    };

    int server_fd = -1;
    std::atomic<bool> isRunning{false};
    std::mutex state_mutex;
    std::shared_mutex lifecycle_mutex;

    std::vector<std::unique_ptr<RingWorker>> workers;
    std::atomic<size_t> next_accept_ring{0};

    void event_loop(RingWorker *worker);
    void enqueue_request(RingWorker *worker, Request *request);
    void arm_wake(RingWorker *worker);
    void notify_worker(RingWorker *worker);
    io_uring_sqe *get_sqe_or_submit(RingWorker *worker);
    RingWorker *pick_worker_for_fd(int fd);
    void invoke_callback(Request *req, int32_t res);
    std::vector<Request *> teardown_locked();

public:
    server();
    ~server();

    server(const server &) = delete;
    server &operator=(const server &) = delete;

    // ip_bytes == nullptr -> INADDR_ANY; sonst 4 IPv4-Bytes
    int start_listener(unsigned short port, const uint8_t *ip_bytes = nullptr, size_t num_rings = 1);
    void stop();

    // Rueckgabe 0 = eingereiht (Callback wird garantiert 1x gerufen), -1 = abgelehnt (kein Callback)
    int add_accept(AcceptCallback callback, void *user_data = nullptr);

    // buffer muss gepinnt/gueltig bleiben, bis callback ausgefuehrt wurde!
    // flags: 0 = liest bis zu `length` Bytes, MSG_WAITALL = wartet auf volle `length` Bytes (oder EOF/Fehler)
    int add_read(int client_fd, void *buffer, size_t length, ReadCallback callback, void *user_data = nullptr, int flags = 0);

    // buffer muss gepinnt/gueltig bleiben, bis callback ausgefuehrt wurde!
    int add_write(int client_fd, const void *buffer, size_t length, WriteCallback callback, void *user_data = nullptr);
};

// --- Flache C-API fuer C# P/Invoke ---
extern "C"
{
    SERVER_API server *server_create();
    SERVER_API void server_destroy(server *srv);
    SERVER_API int server_start_listener(server *srv, uint16_t port, const uint8_t *ip_bytes, size_t num_rings);
    SERVER_API void server_stop(server *srv);
    SERVER_API int server_add_accept(server *srv, AcceptCallback callback, void *user_data);
    SERVER_API int server_add_read(server *srv, int client_fd, void *buffer, size_t length, ReadCallback callback, void *user_data, int flags);
    SERVER_API int server_add_write(server *srv, int client_fd, const void *buffer, size_t length, WriteCallback callback, void *user_data);
    SERVER_API void server_close_fd(int fd);
}