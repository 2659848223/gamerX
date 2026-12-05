/* Feed only the two dedicated evdev devices into the headless Gamescope seat. */
#define _POSIX_C_SOURCE 200809L

#include <errno.h>
#include <fcntl.h>
#include <libei.h>
#include <linux/input.h>
#include <poll.h>
#include <signal.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

struct input_source {
    int fd;
    bool pointer;
    bool drop_until_sync;
    bool held[KEY_MAX + 1];
};

static volatile sig_atomic_t stopping;

static void on_signal(int signal_number)
{
    (void)signal_number;
    stopping = 1;
}

static void send_key(struct ei_device *device, bool pointer, unsigned int code, bool down)
{
    if (pointer)
        ei_device_button_button(device, code, down);
    else
        ei_device_keyboard_key(device, code, down);
}

static void release_source(struct ei *context, struct ei_device *device, struct input_source *source)
{
    for (unsigned int code = 0; code <= KEY_MAX; code++) {
        if (source->held[code]) {
            send_key(device, source->pointer, code, false);
            source->held[code] = false;
        }
    }
    ei_device_frame(device, ei_now(context));
}

static void send_event(struct ei *context, struct ei_device *device,
                       struct input_source *source, const struct input_event *event)
{
    if (event->type == EV_SYN && event->code == SYN_DROPPED) {
        release_source(context, device, source);
        source->drop_until_sync = true;
        return;
    }
    if (event->type == EV_SYN && event->code == SYN_REPORT) {
        source->drop_until_sync = false;
        ei_device_frame(device, ei_now(context));
        return;
    }
    if (source->drop_until_sync)
        return;

    if (event->type == EV_KEY && event->code <= KEY_MAX &&
        (event->value == 0 || event->value == 1)) {
        bool button = event->code == BTN_LEFT || event->code == BTN_RIGHT || event->code == BTN_MIDDLE;
        if (button == source->pointer) {
            source->held[event->code] = event->value != 0;
            send_key(device, source->pointer, event->code, event->value != 0);
        }
    } else if (source->pointer && event->type == EV_REL) {
        switch (event->code) {
        case REL_X:
            ei_device_pointer_motion(device, event->value, 0);
            break;
        case REL_Y:
            ei_device_pointer_motion(device, 0, event->value);
            break;
        case REL_WHEEL:
            ei_device_scroll_discrete(device, 0, -120 * event->value);
            break;
        }
    }
}

static int read_events(struct ei *context, struct ei_device *device, struct input_source *source)
{
    struct input_event batch[64];
    ssize_t length = read(source->fd, batch, sizeof(batch));
    if (length < 0 && (errno == EAGAIN || errno == EINTR))
        return 0;
    if (length <= 0 || (size_t)length % sizeof(*batch))
        return -1;
    for (size_t i = 0; i < (size_t)length / sizeof(*batch); i++)
        send_event(context, device, source, &batch[i]);
    return 0;
}

static bool usable_device(struct ei_device *device)
{
    return ei_device_has_capability(device, EI_DEVICE_CAP_KEYBOARD) &&
           ei_device_has_capability(device, EI_DEVICE_CAP_POINTER) &&
           ei_device_has_capability(device, EI_DEVICE_CAP_BUTTON) &&
           ei_device_has_capability(device, EI_DEVICE_CAP_SCROLL);
}

static bool publish_ready(const char *path)
{
    FILE *file = fopen(path, "w");
    if (file == NULL)
        return false;
    return fclose(file) == 0;
}

int main(int argc, char **argv)
{
    if (argc != 5) {
        fprintf(stderr, "Usage: %s EIS_SOCKET KEYBOARD_EVENT POINTER_EVENT READY_FILE\n", argv[0]);
        return 2;
    }

    int result = 1;
    struct input_source sources[2] = {{.fd = -1}, {.fd = -1, .pointer = true}};
    struct ei *context = ei_new_sender(NULL);
    struct ei_device *device = NULL;
    bool connected = true;
    if (context == NULL)
        return 1;

    struct sigaction action = {.sa_handler = on_signal};
    sigemptyset(&action.sa_mask);
    sigaction(SIGINT, &action, NULL);
    sigaction(SIGTERM, &action, NULL);
    ei_configure_name(context, "Lumine Pilot game inputs");
    if (ei_setup_backend_socket(context, argv[1]) < 0) {
        fprintf(stderr, "Gamescope EIS socket unavailable\n");
        goto cleanup;
    }
    for (size_t i = 0; i < 2; i++) {
        sources[i].fd = open(argv[i + 2], O_RDONLY | O_NONBLOCK | O_CLOEXEC);
        if (sources[i].fd < 0) {
            perror("Could not open the dedicated evdev device");
            goto cleanup;
        }
    }

    struct pollfd fds[] = {
        {.fd = ei_get_fd(context), .events = POLLIN},
        {.fd = sources[0].fd}, {.fd = sources[1].fd},
    };
    unsigned int sequence = 0;
    while (!stopping && connected) {
        fds[1].events = fds[2].events = device ? POLLIN : 0;
        int ready = poll(fds, 3, device ? -1 : 10000);
        if (ready < 0 && errno == EINTR)
            continue;
        if (ready <= 0 || (fds[0].revents & (POLLERR | POLLHUP | POLLNVAL))) {
            fprintf(stderr, "Game compositor input transport stopped\n");
            goto cleanup;
        }
        ei_dispatch(context);
        for (struct ei_event *event; (event = ei_get_event(context)) != NULL; ei_event_unref(event)) {
            switch (ei_event_get_type(event)) {
            case EI_EVENT_SEAT_ADDED:
                ei_seat_bind_capabilities(ei_event_get_seat(event), EI_DEVICE_CAP_KEYBOARD,
                                          EI_DEVICE_CAP_POINTER, EI_DEVICE_CAP_BUTTON,
                                          EI_DEVICE_CAP_SCROLL, NULL);
                break;
            case EI_EVENT_DEVICE_RESUMED:
                if (device == NULL && usable_device(ei_event_get_device(event))) {
                    device = ei_device_ref(ei_event_get_device(event));
                    ei_device_start_emulating(device, ++sequence);
                    if (!publish_ready(argv[4])) {
                        perror("Could not publish game input readiness");
                        connected = false;
                    }
                }
                break;
            case EI_EVENT_DEVICE_PAUSED:
            case EI_EVENT_DEVICE_REMOVED:
                if (device != NULL && device == ei_event_get_device(event)) {
                    device = ei_device_unref(device);
                    connected = false;
                }
                break;
            case EI_EVENT_DISCONNECT:
                connected = false;
                break;
            default:
                break;
            }
        }
        for (size_t i = 0; i < 2 && device && connected; i++) {
            short flags = fds[i + 1].revents;
            if ((flags & (POLLERR | POLLHUP | POLLNVAL)) ||
                ((flags & POLLIN) && read_events(context, device, &sources[i]) != 0)) {
                fprintf(stderr, "Dedicated evdev device disconnected\n");
                goto cleanup;
            }
        }
        ei_dispatch(context);
    }
    result = stopping ? 0 : 1;

cleanup:
    unlink(argv[4]);
    if (device && connected) {
        for (size_t i = 0; i < 2; i++)
            release_source(context, device, &sources[i]);
        ei_device_stop_emulating(device);
        ei_dispatch(context);
    }
    if (device)
        ei_device_unref(device);
    for (size_t i = 0; i < 2; i++) {
        if (sources[i].fd >= 0)
            close(sources[i].fd);
    }
    ei_unref(context);
    return result;
}
