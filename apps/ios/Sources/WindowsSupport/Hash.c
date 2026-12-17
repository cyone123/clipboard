#ifdef _WIN32
#include <windows.h>
#include <bcrypt.h>
#include "WindowsSupport.h"

int clip_sha256(const unsigned char *bytes, unsigned long count, unsigned char *digest) {
    return BCryptHash(BCRYPT_SHA256_ALG_HANDLE, NULL, 0, (PUCHAR)bytes, count, digest, 32);
}
#endif
