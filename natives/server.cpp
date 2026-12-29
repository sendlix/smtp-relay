#include "server.h"

#include <cerrno>
#include <sys/eventfd.h>

constexpr unsigned QUEUE_DEPTH = 256;

server::server() = default;

server::~server()
{
    stop();
}

void server::invoke_callback(Request *req, int32_t res)
{
    switch (req->type)
    {
    case EventType::ACCEPT:
        if (req->accept_cb)
        {
            req->accept_cb(res, req->user_data);
        }
        break;

    case EventType::READ:
        if (req->read_cb)
        {
            req->read_cb(req->client_fd, req->read_buffer, res, req->user_data);
        }
        break;

    case EventType::WRITE:
        if (req->write_cb)
        {
            req->write_cb(req->client_fd, res, req->user_data);
        }
        break;

    case EventType::WAKE:
        break;
    }
}

int server::start_listener(unsigned short port, const uint8_t *ip_bytes, size_t num_rings)
{
    std::lock_guard<std::mutex> state_lock(state_mutex);

    if (isRunning.load(std::memory_order_acquire))
    {
        std::cerr << "Server laeuft bereits\n";
        return 1;
    }

    if (num_rings == 0)
    {
        num_rings = 1;
    }

    {
        std::unique_lock<std::shared_mutex> lock(lifecycle_mutex);

        server_fd = socket(AF_INET, SOCK_STREAM, 0);
        if (server_fd < 0)
        {
            std::cerr << "socket fehlgeschlagen: " << std::strerror(errno) << '\n';
            return 1;
        }

        int opt = 1;
        if (setsockopt(server_fd, SOL_SOCKET, SO_REUSEADDR, &opt, sizeof(opt)) < 0)
        {
            std::cerr << "setsockopt fehlgeschlagen: " << std::strerror(errno) << '\n';
            teardown_locked();
            return 1;
        }

        sockaddr_in addr{};
        addr.sin_family = AF_INET;
        addr.sin_port = htons(port);
        if (ip_bytes != nullptr)
        {
            std::memcpy(&addr.sin_addr.s_addr, ip_bytes, 4);
        }
        else
        {
            addr.sin_addr.s_addr = INADDR_ANY;
        }

        if (bind(server_fd, reinterpret_cast<sockaddr *>(&addr), sizeof(addr)) < 0)
        {
            std::cerr << "bind fehlgeschlagen: " << std::strerror(errno) << '\n';
            teardown_locked();
            return 1;
        }

        if (listen(server_fd, SOMAXCONN) < 0)
        {
            std::cerr << "listen fehlgeschlagen: " << std::strerror(errno) << '\n';
            teardown_locked();
            return 1;
        }

        workers.reserve(num_rings);
        for (size_t i = 0; i < num_rings; ++i)
        {
            auto worker = std::make_unique<RingWorker>();
            worker->wake_request.type = EventType::WAKE;

            // Kein EFD_NONBLOCK, damit io_uring_prep_read sauber im Kernel wartet
            worker->wake_fd = eventfd(0, EFD_CLOEXEC);
            if (worker->wake_fd < 0)
            {
                std::cerr << "eventfd fehlgeschlagen: " << std::strerror(errno) << '\n';
                teardown_locked();
                return 1;
            }

            int ret = io_uring_queue_init(QUEUE_DEPTH, &worker->ring, 0);
            if (ret < 0)
            {
                std::cerr << "io_uring_queue_init fehlgeschlagen: " << std::strerror(-ret) << '\n';
                close(worker->wake_fd);
                worker->wake_fd = -1;
                teardown_locked();
                return 1;
            }
            worker->ring_initialized = true;
            workers.push_back(std::move(worker));
        }

        isRunning.store(true, std::memory_order_release);

        for (auto &worker : workers)
        {
            worker->thread = std::thread(&server::event_loop, this, worker.get());
        }
    }

    return 0;
}

// Wichtig: stop() darf nicht aus einem Worker-Callback heraus aufgerufen werden!
void server::stop()
{
    std::vector<Request *> canceled_requests;

    {
        std::lock_guard<std::mutex> state_lock(state_mutex);

        bool expected = true;
        if (isRunning.compare_exchange_strong(expected, false, std::memory_order_acq_rel))
        {
            for (auto &worker : workers)
            {
                if (worker->wake_fd >= 0)
                {
                    notify_worker(worker.get());
                }
            }
        }

        // 1. Erst alle Worker-Threads beenden (ohne lifecycle_mutex, um Deadlocks mit Callbacks zu vermeiden)
        for (auto &worker : workers)
        {
            if (worker->thread.joinable())
            {
                worker->thread.join();
            }
        }

        // 2. Exklusiv sperren: alle noch laufenden externen add_*-Aufrufe beenden, danach Ringe abbauen
        std::unique_lock<std::shared_mutex> lock(lifecycle_mutex);
        canceled_requests = teardown_locked();
    }

    // 3. Erst NACH io_uring_queue_exit und ausserhalb aller Locks die offenen Requests abbrechen,
    //    damit der Kernel garantiert nicht mehr in C#-Buffer schreibt, wenn C# sie unpinnt.
    for (Request *req : canceled_requests)
    {
        invoke_callback(req, -ECANCELED);
        delete req;
    }
}

std::vector<Request *> server::teardown_locked()
{
    std::vector<Request *> canceled;

    for (auto &worker : workers)
    {
        if (worker->ring_initialized)
        {
            io_uring_queue_exit(&worker->ring);
            worker->ring_initialized = false;
        }

        for (Request *req : worker->in_flight)
        {
            canceled.push_back(req);
        }
        worker->in_flight.clear();

        while (!worker->pending_requests.empty())
        {
            canceled.push_back(worker->pending_requests.front());
            worker->pending_requests.pop();
        }

        if (worker->wake_fd >= 0)
        {
            close(worker->wake_fd);
            worker->wake_fd = -1;
        }
    }
    workers.clear();

    if (server_fd >= 0)
    {
        close(server_fd);
        server_fd = -1;
    }

    return canceled;
}

io_uring_sqe *server::get_sqe_or_submit(RingWorker *worker)
{
    io_uring_sqe *sqe = io_uring_get_sqe(&worker->ring);
    if (!sqe)
    {
        io_uring_submit(&worker->ring);
        sqe = io_uring_get_sqe(&worker->ring);
    }
    return sqe;
}

void server::arm_wake(RingWorker *worker)
{
    io_uring_sqe *sqe = get_sqe_or_submit(worker);
    if (!sqe)
    {
        std::cerr << "Konnte kein SQE fuer wake_fd anfordern\n";
        return;
    }
    io_uring_prep_read(sqe, worker->wake_fd, &worker->wake_buf, sizeof(worker->wake_buf), 0);
    io_uring_sqe_set_data(sqe, &worker->wake_request);
}

void server::notify_worker(RingWorker *worker)
{
    uint64_t val = 1;
    ssize_t ret = write(worker->wake_fd, &val, sizeof(val));
    (void)ret;
}

void server::enqueue_request(RingWorker *worker, Request *request)
{
    {
        std::lock_guard<std::mutex> lock(worker->queue_mutex);
        worker->pending_requests.push(request);
    }
    notify_worker(worker);
}

server::RingWorker *server::pick_worker_for_fd(int fd)
{
    size_t idx = static_cast<size_t>(fd >= 0 ? fd : 0) % workers.size();
    return workers[idx].get();
}

void server::event_loop(RingWorker *worker)
{
    arm_wake(worker);

    while (isRunning.load(std::memory_order_acquire))
    {
        std::queue<Request *> local_queue;
        {
            std::lock_guard<std::mutex> lock(worker->queue_mutex);
            std::swap(local_queue, worker->pending_requests);
        }

        while (!local_queue.empty())
        {
            Request *req = local_queue.front();
            local_queue.pop();

            io_uring_sqe *sqe = get_sqe_or_submit(worker);
            if (!sqe)
            {
                invoke_callback(req, -EAGAIN);
                delete req;
                continue;
            }

            switch (req->type)
            {
            case EventType::ACCEPT:
                io_uring_prep_accept(sqe, server_fd, nullptr, nullptr, 0);
                break;
            case EventType::READ:
                io_uring_prep_recv(sqe, req->client_fd, req->read_buffer, req->length, req->flags);
                break;
            case EventType::WRITE:
                io_uring_prep_send(sqe, req->client_fd, req->write_buffer, req->length, MSG_NOSIGNAL);
                break;
            case EventType::WAKE:
                break;
            }

            io_uring_sqe_set_data(sqe, req);
            worker->in_flight.insert(req);
        }

        int ret = io_uring_submit_and_wait(&worker->ring, 1);
        if (ret < 0)
        {
            if (ret == -EINTR)
            {
                continue;
            }
            std::cerr << "io_uring_submit_and_wait fehlgeschlagen: " << std::strerror(-ret) << '\n';
            break;
        }

        io_uring_cqe *cqe;
        unsigned head;
        unsigned count = 0;
        bool need_rearm_wake = false;

        io_uring_for_each_cqe(&worker->ring, head, cqe)
        {
            ++count;
            auto *req = static_cast<Request *>(io_uring_cqe_get_data(cqe));
            if (!req)
            {
                continue;
            }

            if (req->type == EventType::WAKE)
            {
                need_rearm_wake = true;
                continue;
            }

            worker->in_flight.erase(req);
            int32_t res = cqe->res;

            invoke_callback(req, res);
            delete req;
        }

        io_uring_cq_advance(&worker->ring, count);

        if (need_rearm_wake && isRunning.load(std::memory_order_acquire))
        {
            arm_wake(worker);
        }
    }
}

int server::add_accept(AcceptCallback callback, void *user_data)
{
    std::shared_lock<std::shared_mutex> lock(lifecycle_mutex);
    if (!isRunning.load(std::memory_order_acquire) || workers.empty())
    {
        return -1;
    }

    auto *req = new Request();
    req->type = EventType::ACCEPT;
    req->accept_cb = callback;
    req->user_data = user_data;

    size_t idx = next_accept_ring.fetch_add(1, std::memory_order_relaxed) % workers.size();
    enqueue_request(workers[idx].get(), req);
    return 0;
}

int server::add_read(int client_fd, void *buffer, size_t length, ReadCallback callback, void *user_data, int flags)
{
    std::shared_lock<std::shared_mutex> lock(lifecycle_mutex);
    if (!isRunning.load(std::memory_order_acquire) || workers.empty() || client_fd < 0 || buffer == nullptr || length == 0)
    {
        return -1;
    }

    auto *req = new Request();
    req->type = EventType::READ;
    req->client_fd = client_fd;
    req->read_buffer = buffer;
    req->length = length;
    req->flags = flags;
    req->read_cb = callback;
    req->user_data = user_data;

    enqueue_request(pick_worker_for_fd(client_fd), req);
    return 0;
}

int server::add_write(int client_fd, const void *buffer, size_t length, WriteCallback callback, void *user_data)
{
    std::shared_lock<std::shared_mutex> lock(lifecycle_mutex);
    if (!isRunning.load(std::memory_order_acquire) || workers.empty() || client_fd < 0 || buffer == nullptr || length == 0)
    {
        return -1;
    }

    auto *req = new Request();
    req->type = EventType::WRITE;
    req->client_fd = client_fd;
    req->write_buffer = buffer;
    req->length = length;
    req->write_cb = callback;
    req->user_data = user_data;

    enqueue_request(pick_worker_for_fd(client_fd), req);
    return 0;
}

// --- C-API Implementierung ---
extern "C"
{
    SERVER_API server *server_create()
    {
        return new server();
    }

    SERVER_API void server_destroy(server *srv)
    {
        delete srv;
    }

    SERVER_API int server_start_listener(server *srv, uint16_t port, const uint8_t *ip_bytes, size_t num_rings)
    {
        return srv ? srv->start_listener(port, ip_bytes, num_rings) : -1;
    }

    SERVER_API void server_stop(server *srv)
    {
        if (srv)
        {
            srv->stop();
        }
    }

    SERVER_API int server_add_accept(server *srv, AcceptCallback callback, void *user_data)
    {
        return srv ? srv->add_accept(callback, user_data) : -1;
    }

    SERVER_API int server_add_read(server *srv, int client_fd, void *buffer, size_t length, ReadCallback callback, void *user_data, int flags)
    {
        return srv ? srv->add_read(client_fd, buffer, length, callback, user_data, flags) : -1;
    }

    SERVER_API int server_add_write(server *srv, int client_fd, const void *buffer, size_t length, WriteCallback callback, void *user_data)
    {
        return srv ? srv->add_write(client_fd, buffer, length, callback, user_data) : -1;
    }

    SERVER_API void server_close_fd(int fd)
    {
        if (fd >= 0)
        {
            close(fd);
        }
    }
}