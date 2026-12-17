#ifdef _WIN32
#include <winsqlite/winsqlite3.h>
int clip_sha256(const unsigned char *bytes, unsigned long count, unsigned char *digest);
#endif
