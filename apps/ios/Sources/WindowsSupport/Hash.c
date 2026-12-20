#ifdef _WIN32
#include <windows.h>
#include <bcrypt.h>
#include "WindowsSupport.h"

int clip_sha256(const unsigned char *bytes, unsigned long count, unsigned char *digest) {
    return BCryptHash(BCRYPT_SHA256_ALG_HANDLE, NULL, 0, (PUCHAR)bytes, count, digest, 32);
}
void *clip_hash_start(void) {
    BCRYPT_HASH_HANDLE handle = NULL;
    if (BCryptCreateHash(BCRYPT_SHA256_ALG_HANDLE, &handle, NULL, 0, NULL, 0, 0)) return NULL;
    return handle;
}
int clip_hash_add(void *handle, const unsigned char *bytes, unsigned long n) {
    return BCryptHashData(handle, (PUCHAR)bytes, n, 0);
}
int clip_hash_finish(void *handle, unsigned char *digest) {
    return BCryptFinishHash(handle, digest, 32, 0);
}
void clip_hash_free(void *handle) { BCryptDestroyHash(handle); }
#endif
