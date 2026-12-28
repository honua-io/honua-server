#define _POSIX_C_SOURCE 200809L
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

extern char **environ;

#define MAX_SECRET_BYTES 65536U

static void secure_zero(void *ptr, size_t len)
{
    if (ptr == NULL || len == 0)
        return;
    volatile unsigned char *bytes = (volatile unsigned char *)ptr;
    while (len-- > 0)
        *bytes++ = 0;
}

static char *finalize_secret_buffer(char *value, size_t length, size_t *out_len)
{
    if (length == 0 || memchr(value, '\0', length) != NULL) {
        secure_zero(value, MAX_SECRET_BYTES + 1);
        free(value);
        return NULL;
    }
    while (length > 0 && (value[length - 1] == '\n' || value[length - 1] == '\r'))
        --length;
    if (length == 0) {
        secure_zero(value, MAX_SECRET_BYTES + 1);
        free(value);
        return NULL;
    }
    value[length] = '\0';
    *out_len = length;
    return value;
}

static char *read_bounded_fd(int fd, size_t *out_len)
{
    char *value = malloc(MAX_SECRET_BYTES + 1);
    if (value == NULL)
        return NULL;
    size_t length = 0;
    for (;;) {
        ssize_t n = read(fd, value + length, (MAX_SECRET_BYTES + 1) - length);
        if (n < 0) {
            if (errno == EINTR)
                continue;
            secure_zero(value, MAX_SECRET_BYTES + 1);
            free(value);
            return NULL;
        }
        if (n == 0)
            break;
        length += (size_t)n;
        if (length > MAX_SECRET_BYTES) {
            secure_zero(value, MAX_SECRET_BYTES + 1);
            free(value);
            return NULL;
        }
    }
    return finalize_secret_buffer(value, length, out_len);
}

static char *read_secret(const char *path, size_t *out_len)
{
    int flags = O_RDONLY | O_CLOEXEC | O_NOCTTY | O_NONBLOCK;
    int fd = open(path, flags);
    if (fd < 0)
        return NULL;
    struct stat st;
    if (fstat(fd, &st) != 0 || !S_ISREG(st.st_mode) || st.st_size < 0 ||
        (uintmax_t)st.st_size > MAX_SECRET_BYTES) {
        close(fd);
        return NULL;
    }
    char *value = read_bounded_fd(fd, out_len);
    close(fd);
    return value;
}

static int load_setting(char *reference)
{
    const char prefix[] = "HONUA_SECRET_FILE__";
    char *separator = strchr(reference, '=');
    if (separator == NULL || strncmp(reference, prefix, sizeof(prefix) - 1) != 0)
        return 0;
    *separator = '\0';
    size_t secret_len = 0;
    char *value = read_secret(separator + 1, &secret_len);
    if (value == NULL || value[0] == '\0') {
        secure_zero(value, secret_len);
        free(value);
        return 1;
    }
    int result = setenv(reference + sizeof(prefix) - 1, value, 1);
    secure_zero(value, secret_len);
    free(value);
    return result == 0 ? unsetenv(reference) != 0 : 1;
}

static int load_settings(void)
{
    size_t count = 0;
    while (environ[count] != NULL)
        ++count;
    char **snapshot = calloc(count + 1, sizeof(char *));
    if (snapshot == NULL)
        return 1;
    int result = 0;
    for (size_t index = 0; index < count; ++index) {
        snapshot[index] = strdup(environ[index]);
        if (snapshot[index] == NULL) {
            result = 1;
            break;
        }
    }
    for (size_t index = 0; index < count && result == 0; ++index)
        result = load_setting(snapshot[index]);
    for (size_t index = 0; index < count; ++index) {
        if (snapshot[index] != NULL) {
            secure_zero(snapshot[index], strlen(snapshot[index]));
            free(snapshot[index]);
        }
    }
    free(snapshot);
    return result;
}

static int format_password_metrics(const char *password, size_t pw_len, size_t *out_formatted_len)
{
    size_t quotes = 0;
    int needs_quote = (password[0] == ' ' || password[0] == '\t' ||
                       password[pw_len - 1] == ' ' || password[pw_len - 1] == '\t');
    for (size_t i = 0; i < pw_len; ++i) {
        if (password[i] == '\r' || password[i] == '\n')
            return -1;
        if (password[i] == '\'') {
            ++quotes;
            needs_quote = 1;
        } else if (password[i] == ';' || password[i] == '"' || password[i] == '=') {
            needs_quote = 1;
        }
    }
    size_t extra = quotes + (needs_quote ? 2U : 0U);
    if (pw_len > SIZE_MAX - extra)
        return -1;
    *out_formatted_len = pw_len + extra;
    return needs_quote;
}

static int append_database_password(const char *connection, const char *password, size_t pw_len)
{
    size_t formatted_len = 0;
    int needs_quote = format_password_metrics(password, pw_len, &formatted_len);
    if (needs_quote < 0)
        return 1;
    size_t conn_len = strlen(connection);
    const size_t suffix_len = sizeof(";Password=");
    if (conn_len > SIZE_MAX - suffix_len || formatted_len > SIZE_MAX - (conn_len + suffix_len))
        return 1;
    size_t capacity = conn_len + suffix_len + formatted_len;
    if (capacity > (size_t)INT_MAX)
        return 1;
    char *value = malloc(capacity);
    if (value == NULL)
        return 1;
    int written = snprintf(value, capacity, "%s;Password=", connection);
    if (written < 0 || (size_t)written >= capacity || (size_t)written + formatted_len >= capacity) {
        secure_zero(value, capacity);
        free(value);
        return 1;
    }
    size_t offset = (size_t)written;
    if (needs_quote)
        value[offset++] = '\'';
    for (size_t i = 0; i < pw_len; ++i) {
        if (password[i] == '\'')
            value[offset++] = '\'';
        value[offset++] = password[i];
    }
    if (needs_quote)
        value[offset++] = '\'';
    value[offset] = '\0';
    int result = setenv("ConnectionStrings__DefaultConnection", value, 1);
    secure_zero(value, capacity);
    free(value);
    return result == 0 ? 0 : 1;
}

static int load_database_password(void)
{
    const char *path = getenv("HONUA_DATABASE_PASSWORD_FILE");
    if (path == NULL || path[0] == '\0')
        return 0;
    const char *connection = getenv("ConnectionStrings__DefaultConnection");
    if (connection == NULL || connection[0] == '\0')
        return 1;
    size_t pw_len = 0;
    char *password = read_secret(path, &pw_len);
    if (password == NULL || password[0] == '\0') {
        secure_zero(password, pw_len);
        free(password);
        return 1;
    }
    int result = append_database_password(connection, password, pw_len);
    secure_zero(password, pw_len);
    free(password);
    return result == 0 ? unsetenv("HONUA_DATABASE_PASSWORD_FILE") != 0 : 1;
}

int main(int argc, char **argv)
{
    if (argc < 2 || load_settings() != 0 || load_database_password() != 0) {
        fputs("Unable to load secret files; refusing startup.\n", stderr);
        return 1;
    }
    execvp(argv[1], argv + 1);
    fputs("Unable to start application.\n", stderr);
    return 1;
}
