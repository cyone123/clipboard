#ifdef _WIN32
#include <winsqlite/winsqlite3.h>
int clip_sha256(const unsigned char *bytes, unsigned long count, unsigned char *digest);
void *clip_hash_start(void);
int clip_hash_add(void *handle, const unsigned char *bytes, unsigned long n);
int clip_hash_finish(void *handle, unsigned char *digest);
void clip_hash_free(void *handle);
#endif
