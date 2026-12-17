#include <stddef.h>

void svl_clear_icache(void *start, size_t len) {
    if (start && len > 0) {
        __builtin___clear_cache((char *)start, (char *)start + len);
    }
}
