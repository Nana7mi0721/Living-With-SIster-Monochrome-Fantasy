#import <Foundation/Foundation.h>
#import <UIKit/UIKit.h>
#import <UniformTypeIdentifiers/UniformTypeIdentifiers.h>
#import <CommonCrypto/CommonDigest.h>
#import <Network/Network.h>
#import <objc/runtime.h>

#include <arpa/inet.h>
#include <atomic>
#include <errno.h>
#include <fcntl.h>
#include <ifaddrs.h>
#include <limits.h>
#include <net/if.h>
#include <netinet/in.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <unistd.h>

#define LWSMF_IOS_EXPORT __attribute__((visibility("default"))) __attribute__((used))

extern "C" LWSMF_IOS_EXPORT void lwsmf_ios_handle_open_url(NSURL *url, BOOL isColdStart);

@class LwsmfDocumentPickerDelegate;

namespace {

static constexpr uint64_t kLwsmfMaxImportBytes = 256ULL * 1024ULL * 1024ULL;
static constexpr uint64_t kLwsmfMaxModImportBytes = 512ULL * 1024ULL * 1024ULL;
static constexpr uint64_t kLwsmfMaxBatchBytes = 256ULL * 1024ULL * 1024ULL;
static constexpr uint64_t kLwsmfMaxTotalStagingBytes = 512ULL * 1024ULL * 1024ULL;
static constexpr uint64_t kLwsmfMaxExportBytes = 256ULL * 1024ULL * 1024ULL;
static constexpr uint64_t kLwsmfMaxSingleSaveBytes = 32ULL * 1024ULL * 1024ULL;
static constexpr NSUInteger kLwsmfMaxBatchFiles = 20;
static constexpr NSUInteger kLwsmfMaxPendingBatches = 16;
static constexpr size_t kLwsmfStreamChunkBytes = 65536;
static constexpr NSTimeInterval kLwsmfPresentWatchdogSeconds = 1.2;
static constexpr NSTimeInterval kLwsmfDetachedDebounceSeconds = 0.45;
static constexpr NSTimeInterval kLwsmfExpiredTempSeconds = 300.0;
static constexpr NSTimeInterval kLwsmfOrphanStagingSeconds = 24.0 * 3600.0;
static constexpr NSTimeInterval kLwsmfUrlDedupWindowSeconds = 3.0;

static id LwsmfPickerLock() {
    static NSObject *lockObj = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        lockObj = [[NSObject alloc] init];
    });
    return lockObj;
}

static id LwsmfStagingLock() {
    static NSObject *lockObj = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        lockObj = [[NSObject alloc] init];
    });
    return lockObj;
}

static id LwsmfHookLock() {
    static NSObject *lockObj = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        lockObj = [[NSObject alloc] init];
    });
    return lockObj;
}

static dispatch_queue_t LwsmfStagingWorkQueue() {
    static dispatch_queue_t queue = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        queue = dispatch_queue_create("com.lwsmf.remake.ios.import_staging", DISPATCH_QUEUE_SERIAL);
    });
    return queue;
}

static BOOL sActive = NO;
static BOOL sPresentationFinished = NO;
static BOOL sImportCopyInFlight = NO;
static BOOL sDismissCheckPending = NO;
static NSTimeInterval sDetachedSinceUptime = 0.0;
static BOOL sResultReady = NO;
static int sResultStatus = 0;
static NSString *sResultPath = nil;
static NSString *sResultError = nil;
static uint64_t sGeneration = 0;
static LwsmfDocumentPickerDelegate *sActiveDelegate = nil;
static UIDocumentPickerViewController *sActivePicker = nil;
static __weak UIViewController *sPresentingRoot = nil;
static NSString *sExportStagingDir = nil;
static NSString *sPendingImportDir = nil;

static NSMutableArray<NSDictionary *> *sPendingBatches = nil;
static BOOL sPendingBatchesLoaded = NO;
static NSMutableDictionary<NSString *, NSNumber *> *sRecentHandledUrls = nil;
static NSMutableDictionary<NSString *, NSValue *> *sOriginalImps = nil;
static NSMutableSet<NSString *> *sHookedClassSelectors = nil;
static std::atomic<int> sCachedMaxRefreshRateHz{0};

static void LwsmfRefreshCachedMaxRefreshRateOnMain(void) {
    NSInteger maxFps = 0;
    if (@available(iOS 13.0, *)) {
        for (UIScene *scene in UIApplication.sharedApplication.connectedScenes) {
            if ([scene isKindOfClass:[UIWindowScene class]]) {
                UIWindowScene *winScene = (UIWindowScene *)scene;
                if (winScene.screen != nil && winScene.screen.maximumFramesPerSecond > maxFps) {
                    maxFps = winScene.screen.maximumFramesPerSecond;
                }
            }
        }
    }
    if (maxFps <= 0) {
        maxFps = UIScreen.mainScreen.maximumFramesPerSecond;
    }
    if (maxFps > 0 && maxFps <= 1000) {
        sCachedMaxRefreshRateHz.store((int)maxFps, std::memory_order_relaxed);
    }
}

static NSString *LwsmfTruncateUtf8Scalars(NSString *input, NSUInteger maxBytes) {
    if (input == nil || input.length == 0 || maxBytes == 0) {
        return @"";
    }
    NSMutableString *out = [NSMutableString stringWithCapacity:MIN(input.length, maxBytes)];
    NSUInteger usedBytes = 0;
    NSUInteger i = 0;
    NSUInteger len = input.length;
    while (i < len) {
        unichar c1 = [input characterAtIndex:i];
        uint32_t cp = c1;
        NSUInteger step = 1;
        if (c1 >= 0xD800 && c1 <= 0xDBFF) {
            if (i + 1 < len) {
                unichar c2 = [input characterAtIndex:(i + 1)];
                if (c2 >= 0xDC00 && c2 <= 0xDFFF) {
                    cp = 0x10000u + (((uint32_t)(c1 - 0xD800) << 10) | (uint32_t)(c2 - 0xDC00));
                    step = 2;
                } else {
                    i += 1;
                    continue;
                }
            } else {
                break;
            }
        } else if (c1 >= 0xDC00 && c1 <= 0xDFFF) {
            i += 1;
            continue;
        }
        NSUInteger cpBytes = (cp <= 0x7Fu) ? 1 : (cp <= 0x7FFu ? 2 : (cp <= 0xFFFFu ? 3 : 4));
        if (usedBytes + cpBytes > maxBytes) {
            break;
        }
        [out appendString:[input substringWithRange:NSMakeRange(i, step)]];
        usedBytes += cpBytes;
        i += step;
    }
    return out;
}

static BOOL LwsmfHasWindowsDeviceStem(NSString *name) {
    NSRange dot = [name rangeOfString:@"."];
    NSString *stem = dot.location == NSNotFound ? name : [name substringToIndex:dot.location];
    stem = [stem stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]].uppercaseString;
    if ([stem isEqualToString:@"CON"] || [stem isEqualToString:@"PRN"]
        || [stem isEqualToString:@"AUX"] || [stem isEqualToString:@"NUL"]) {
        return YES;
    }
    if (stem.length == 4 && ([stem hasPrefix:@"COM"] || [stem hasPrefix:@"LPT"])) {
        unichar digit = [stem characterAtIndex:3];
        return digit >= '1' && digit <= '9';
    }
    return NO;
}

static NSString *LwsmfSanitizeFilename(NSString *rawName, NSString *fallback) {
    static constexpr NSUInteger kMaxFilenameUtf8Bytes = 200;
    if (rawName == nil || rawName.length == 0) {
        return fallback;
    }
    NSString *normalized = [rawName stringByReplacingOccurrencesOfString:@"\\" withString:@"/"];
    NSString *leaf = [normalized lastPathComponent];
    if (leaf == nil || leaf.length == 0) {
        return fallback;
    }
    NSMutableString *cleaned = [NSMutableString stringWithCapacity:leaf.length];
    NSCharacterSet *controlChars = [NSCharacterSet controlCharacterSet];
    NSCharacterSet *reservedChars = [NSCharacterSet characterSetWithCharactersInString:@"<>:\"/\\|?*"];
    for (NSUInteger i = 0; i < leaf.length; i++) {
        unichar ch = [leaf characterAtIndex:i];
        if ([controlChars characterIsMember:ch] || ch == 0) {
            continue;
        }
        if ([reservedChars characterIsMember:ch]) {
            [cleaned appendString:@"_"];
        } else {
            [cleaned appendFormat:@"%C", ch];
        }
    }
    NSMutableCharacterSet *edges = [[NSCharacterSet whitespaceAndNewlineCharacterSet] mutableCopy];
    [edges addCharactersInString:@"."];
    NSString *trimmed = [cleaned stringByTrimmingCharactersInSet:edges];
    while ([trimmed containsString:@".."]) {
        trimmed = [trimmed stringByReplacingOccurrencesOfString:@".." withString:@"_"];
    }
    if (trimmed.length == 0) {
        return fallback;
    }
    if (LwsmfHasWindowsDeviceStem(trimmed)) {
        trimmed = [@"_" stringByAppendingString:trimmed];
    }
    // Strip any unpaired UTF-16 surrogates even when total length is small.
    NSUInteger utf8Bytes = [trimmed lengthOfBytesUsingEncoding:NSUTF8StringEncoding];
    if (utf8Bytes == 0) {
        trimmed = LwsmfTruncateUtf8Scalars(trimmed, kMaxFilenameUtf8Bytes);
        utf8Bytes = [trimmed lengthOfBytesUsingEncoding:NSUTF8StringEncoding];
    }
    if (utf8Bytes > kMaxFilenameUtf8Bytes) {
        NSRange dotRange = [trimmed rangeOfString:@"." options:NSBackwardsSearch];
        if (dotRange.location != NSNotFound && dotRange.location > 0 && dotRange.location + 1 < trimmed.length) {
            NSString *ext = [trimmed substringFromIndex:dotRange.location];
            NSUInteger extBytes = [ext lengthOfBytesUsingEncoding:NSUTF8StringEncoding];
            if (extBytes >= 2 && extBytes <= 32) {
                NSString *stem = [trimmed substringToIndex:dotRange.location];
                NSString *cutStem = [LwsmfTruncateUtf8Scalars(stem, kMaxFilenameUtf8Bytes - extBytes)
                    stringByTrimmingCharactersInSet:edges];
                if (cutStem.length > 0) {
                    trimmed = [cutStem stringByAppendingString:ext];
                } else {
                    trimmed = LwsmfTruncateUtf8Scalars(trimmed, kMaxFilenameUtf8Bytes);
                }
            } else {
                trimmed = LwsmfTruncateUtf8Scalars(trimmed, kMaxFilenameUtf8Bytes);
            }
        } else {
            trimmed = LwsmfTruncateUtf8Scalars(trimmed, kMaxFilenameUtf8Bytes);
        }
    }
    trimmed = [trimmed stringByTrimmingCharactersInSet:edges];
    if (trimmed.length == 0 || LwsmfHasWindowsDeviceStem(trimmed)) {
        return fallback;
    }
    return trimmed;
}

static BOOL LwsmfIsSafeBatchId(NSString *batchId) {
    if (batchId == nil || batchId.length == 0 || batchId.length > 64) {
        return NO;
    }
    for (NSUInteger i = 0; i < batchId.length; i++) {
        unichar ch = [batchId characterAtIndex:i];
        BOOL ok = (ch >= 'a' && ch <= 'z')
            || (ch >= 'A' && ch <= 'Z')
            || (ch >= '0' && ch <= '9')
            || ch == '_'
            || ch == '-';
        if (!ok) {
            return NO;
        }
    }
    return YES;
}

static NSString *LwsmfNormalizeVarPrefix(NSString *path) {
    if (path == nil || path.length == 0) {
        return path;
    }
    NSString *std = path.stringByStandardizingPath;
    if ([std isEqualToString:@"/var"]) {
        return @"/private/var";
    }
    if ([std hasPrefix:@"/var/"]) {
        return [@"/private" stringByAppendingString:std];
    }
    if ([std isEqualToString:@"/tmp"]) {
        return @"/private/tmp";
    }
    if ([std hasPrefix:@"/tmp/"]) {
        return [@"/private" stringByAppendingString:std];
    }
    return std;
}

static NSString *LwsmfCanonicalizePath(NSString *path) {
    if (path == nil || path.length == 0) {
        return nil;
    }
    char resolved[PATH_MAX];
    if (realpath(path.fileSystemRepresentation, resolved) != nullptr) {
        return LwsmfNormalizeVarPrefix([NSString stringWithUTF8String:resolved]);
    }
    return LwsmfNormalizeVarPrefix(path);
}

static NSString *LwsmfStagingRootDir() {
    NSArray<NSString *> *caches = NSSearchPathForDirectoriesInDomains(NSCachesDirectory, NSUserDomainMask, YES);
    NSString *cachesDir = caches.firstObject;
    if (cachesDir == nil || cachesDir.length == 0) {
        return nil;
    }
    return [cachesDir stringByAppendingPathComponent:@"ImportStaging"];
}

static NSString *LwsmfCanonicalDocumentsDir() {
    NSArray<NSString *> *docs = NSSearchPathForDirectoriesInDomains(NSDocumentDirectory, NSUserDomainMask, YES);
    NSString *docsDir = docs.firstObject;
    if (docsDir == nil || docsDir.length == 0) {
        return nil;
    }
    return LwsmfCanonicalizePath(docsDir);
}

static NSString *LwsmfDocumentsInboxDir() {
    NSString *docsDir = LwsmfCanonicalDocumentsDir();
    if (docsDir == nil || docsDir.length == 0) {
        return nil;
    }
    return LwsmfCanonicalizePath([docsDir stringByAppendingPathComponent:@"Inbox"]);
}

static NSString *LwsmfCanonicalLibraryDir() {
    NSArray<NSString *> *libs = NSSearchPathForDirectoriesInDomains(NSLibraryDirectory, NSUserDomainMask, YES);
    NSString *libDir = libs.firstObject;
    if (libDir == nil || libDir.length == 0) {
        return nil;
    }
    return LwsmfCanonicalizePath(libDir);
}

static BOOL LwsmfPathEqualsOrInsideDir(NSString *candidate, NSString *dir) {
    if (candidate == nil || dir == nil || dir.length == 0) {
        return NO;
    }
    NSString *normCand = LwsmfNormalizeVarPrefix(candidate);
    NSString *normDir = LwsmfNormalizeVarPrefix(dir);
    if ([normCand isEqualToString:normDir]) {
        return YES;
    }
    return [normCand hasPrefix:[normDir stringByAppendingString:@"/"]];
}

static uint64_t LwsmfComputeDirectoryBytes(NSString *rootDir) {
    if (rootDir == nil || rootDir.length == 0) {
        return 0ULL;
    }
    NSFileManager *fm = [[NSFileManager alloc] init];
    NSDirectoryEnumerator<NSURL *> *en = [fm enumeratorAtURL:[NSURL fileURLWithPath:rootDir]
                                  includingPropertiesForKeys:@[NSURLIsRegularFileKey, NSURLFileSizeKey]
                                                     options:0
                                                errorHandler:nil];
    uint64_t total = 0ULL;
    for (NSURL *fileUrl in en) {
        NSNumber *isReg = nil;
        if (![fileUrl getResourceValue:&isReg forKey:NSURLIsRegularFileKey error:nil] || ![isReg boolValue]) {
            continue;
        }
        NSNumber *sz = nil;
        if ([fileUrl getResourceValue:&sz forKey:NSURLFileSizeKey error:nil] && sz != nil && sz.unsignedLongLongValue > 0ULL) {
            total += sz.unsignedLongLongValue;
        }
    }
    return total;
}

static NSString *LwsmfCanonicalCachesDir() {
    NSArray<NSString *> *caches = NSSearchPathForDirectoriesInDomains(NSCachesDirectory, NSUserDomainMask, YES);
    NSString *cachesDir = caches.firstObject;
    if (cachesDir == nil || cachesDir.length == 0) {
        return nil;
    }
    return LwsmfCanonicalizePath(cachesDir);
}

static BOOL LwsmfIsAllowedExportSourcePath(NSString *canonicalPath) {
    if (canonicalPath == nil || canonicalPath.length == 0) {
        return NO;
    }
    NSString *docsDir = LwsmfCanonicalDocumentsDir();
    NSString *cachesDir = LwsmfCanonicalCachesDir();
    NSString *tmpDir = LwsmfCanonicalizePath(NSTemporaryDirectory());
    return LwsmfPathEqualsOrInsideDir(canonicalPath, docsDir)
        || LwsmfPathEqualsOrInsideDir(canonicalPath, cachesDir)
        || LwsmfPathEqualsOrInsideDir(canonicalPath, tmpDir);
}

static BOOL LwsmfCheckAvailableDiskSpace(NSString *dirPath, uint64_t fileBytes, BOOL isModMode = NO);

static BOOL LwsmfCopyExportFileNoFollow(NSString *srcPath, NSString *destPath, uint64_t maxBytes, NSString **outError = nullptr) {
    int srcFd = open(srcPath.fileSystemRepresentation, O_RDONLY | O_NOFOLLOW | O_NONBLOCK);
    if (srcFd < 0) {
        if (outError != nullptr) {
            *outError = @"无法读取导出源文件";
        }
        return NO;
    }
    struct stat st {};
    if (fstat(srcFd, &st) != 0 || !S_ISREG(st.st_mode) || st.st_size <= 0 || (uint64_t)st.st_size > maxBytes) {
        close(srcFd);
        if (outError != nullptr) {
            *outError = @"导出源文件不可用或超过大小上限";
        }
        return NO;
    }
    NSString *destParent = LwsmfNormalizeVarPrefix(destPath.stringByDeletingLastPathComponent);
    if (destParent == nil || destParent.length == 0 || !LwsmfCheckAvailableDiskSpace(destParent, (uint64_t)st.st_size, NO)) {
        close(srcFd);
        if (outError != nullptr) {
            *outError = @"可用存储空间不足（需 >= 2.5 倍文件大小）";
        }
        return NO;
    }
    int dstFd = open(destPath.fileSystemRepresentation, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW, 0600);
    if (dstFd < 0) {
        close(srcFd);
        if (outError != nullptr) {
            *outError = @"创建导出暂存文件失败";
        }
        return NO;
    }
    uint8_t buf[kLwsmfStreamChunkBytes];
    uint64_t copied = 0ULL;
    BOOL ok = YES;
    while (true) {
        ssize_t n = read(srcFd, buf, sizeof(buf));
        if (n == 0) {
            break;
        }
        if (n < 0) {
            if (errno == EINTR) continue;
            ok = NO;
            break;
        }
        copied += (uint64_t)n;
        if (copied > maxBytes) {
            ok = NO;
            break;
        }
        ssize_t off = 0;
        while (off < n) {
            ssize_t w = write(dstFd, buf + off, (size_t)(n - off));
            if (w < 0) {
                if (errno == EINTR) continue;
                ok = NO;
                break;
            }
            off += w;
        }
        if (!ok) break;
    }
    close(srcFd);
    if (ok && fsync(dstFd) != 0) {
        ok = NO;
    }
    close(dstFd);
    if (!ok || copied == 0ULL) {
        unlink(destPath.fileSystemRepresentation);
        if (outError != nullptr) {
            *outError = @"复制导出文件失败";
        }
        return NO;
    }
    return YES;
}

static NSString *LwsmfPendingManifestPath(NSString *stagingRoot) {
    if (stagingRoot == nil || stagingRoot.length == 0) {
        return nil;
    }
    return [stagingRoot stringByAppendingPathComponent:@"pending_imports.json"];
}

static BOOL LwsmfLoadPendingBatchesLocked() {
    if (sPendingBatchesLoaded) {
        return YES;
    }
    if (sPendingBatches == nil) {
        sPendingBatches = [NSMutableArray array];
    }

    NSString *manifestPath = LwsmfPendingManifestPath(LwsmfStagingRootDir());
    if (manifestPath == nil) {
        return NO;
    }

    int fd = open(manifestPath.fileSystemRepresentation, O_RDONLY | O_NOFOLLOW | O_NONBLOCK);
    if (fd < 0) {
        if (errno == ENOENT) {
            sPendingBatches = [NSMutableArray array];
            sPendingBatchesLoaded = YES;
            return YES;
        }
        return NO;
    }

    static constexpr size_t kMaxManifestReadBytes = 16U * 1024U * 1024U;
    NSMutableData *data = [NSMutableData data];
    uint8_t buf[8192];
    BOOL readOk = YES;
    while (true) {
        ssize_t n = read(fd, buf, sizeof(buf));
        if (n < 0) {
            if (errno == EINTR) {
                continue;
            }
            readOk = NO;
            break;
        }
        if (n == 0) {
            break;
        }
        if (data.length + (NSUInteger)n > kMaxManifestReadBytes) {
            readOk = NO;
            break;
        }
        [data appendBytes:buf length:(NSUInteger)n];
    }
    close(fd);

    if (!readOk) {
        return NO;
    }

    NSMutableArray<NSDictionary *> *loaded = [NSMutableArray array];
    if (data.length > 0) {
        NSError *jsonErr = nil;
        id parsed = [NSJSONSerialization JSONObjectWithData:data options:0 error:&jsonErr];
        if (jsonErr == nil && parsed != nil) {
            NSArray *items = nil;
            if ([parsed isKindOfClass:[NSArray class]]) {
                items = (NSArray *)parsed;
            } else if ([parsed isKindOfClass:[NSDictionary class]]) {
                id batchesObj = ((NSDictionary *)parsed)[@"batches"];
                if ([batchesObj isKindOfClass:[NSArray class]]) {
                    items = (NSArray *)batchesObj;
                }
            }
            if (items != nil) {
                for (id entry in items) {
                    if (![entry isKindOfClass:[NSDictionary class]]) {
                        continue;
                    }
                    NSDictionary *dict = (NSDictionary *)entry;
                    id batchId = dict[@"batch_id"];
                    if ([batchId isKindOfClass:[NSString class]] && LwsmfIsSafeBatchId((NSString *)batchId)) {
                        [loaded addObject:dict];
                    }
                }
            }
        }
    }

    sPendingBatches = loaded;
    sPendingBatchesLoaded = YES;
    return YES;
}

static BOOL LwsmfSavePendingBatchesLocked() {
    NSString *stagingRoot = LwsmfStagingRootDir();
    NSString *manifestPath = LwsmfPendingManifestPath(stagingRoot);
    if (stagingRoot == nil || manifestPath == nil) {
        return NO;
    }
    NSFileManager *fm = [NSFileManager defaultManager];
    if (![fm createDirectoryAtPath:stagingRoot withIntermediateDirectories:YES attributes:nil error:nil]) {
        return NO;
    }

    NSDictionary *envelope = @{
        @"schema_version": @(1),
        @"batches": sPendingBatches ?: @[],
    };
    NSError *jsonErr = nil;
    NSData *jsonData = [NSJSONSerialization dataWithJSONObject:envelope
                                                       options:NSJSONWritingWithoutEscapingSlashes
                                                         error:&jsonErr];
    if (jsonData == nil || jsonErr != nil) {
        return NO;
    }

    NSString *tmpPath = [stagingRoot stringByAppendingPathComponent:
        [NSString stringWithFormat:@"pending_imports.json.tmp.%@", NSUUID.UUID.UUIDString]];
    int fd = open(tmpPath.fileSystemRepresentation, O_WRONLY | O_CREAT | O_TRUNC, 0600);
    if (fd < 0) {
        return NO;
    }
    const uint8_t *ptr = (const uint8_t *)jsonData.bytes;
    size_t remaining = (size_t)jsonData.length;
    BOOL writeOk = YES;
    while (remaining > 0) {
        ssize_t written = write(fd, ptr, remaining);
        if (written < 0) {
            if (errno == EINTR) {
                continue;
            }
            writeOk = NO;
            break;
        }
        ptr += written;
        remaining -= (size_t)written;
    }
    if (writeOk && fsync(fd) != 0) {
        writeOk = NO;
    }
    close(fd);

    if (!writeOk || rename(tmpPath.fileSystemRepresentation, manifestPath.fileSystemRepresentation) != 0) {
        unlink(tmpPath.fileSystemRepresentation);
        return NO;
    }
    return YES;
}

static void LwsmfScheduleStagingOrphanCleanupOnce() {
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        dispatch_async(dispatch_get_global_queue(QOS_CLASS_BACKGROUND, 0), ^{
            @autoreleasepool {
                NSString *stagingRoot = LwsmfStagingRootDir();
                if (stagingRoot == nil || stagingRoot.length == 0) {
                    return;
                }
                NSMutableSet<NSString *> *activeBatchIds = [NSMutableSet set];
                BOOL loadedOk = NO;
                @synchronized(LwsmfStagingLock()) {
                    loadedOk = LwsmfLoadPendingBatchesLocked();
                    if (loadedOk) {
                        for (NSDictionary *batch in sPendingBatches) {
                            id bid = batch[@"batch_id"];
                            if ([bid isKindOfClass:[NSString class]]) {
                                [activeBatchIds addObject:(NSString *)bid];
                            }
                        }
                    }
                }
                if (!loadedOk) {
                    return;
                }

                NSFileManager *fm = [[NSFileManager alloc] init];
                NSArray<NSString *> *entries = [fm contentsOfDirectoryAtPath:stagingRoot error:nil];
                if (entries == nil) {
                    return;
                }
                NSDate *now = [NSDate date];
                for (NSString *name in entries) {
                    if ([name isEqualToString:@"pending_imports.json"] || [name hasPrefix:@"pending_imports.json.tmp."]) {
                        continue;
                    }
                    if ([activeBatchIds containsObject:name]) {
                        continue;
                    }
                    NSString *fullPath = [stagingRoot stringByAppendingPathComponent:name];
                    NSDictionary<NSFileAttributeKey, id> *attrs = [fm attributesOfItemAtPath:fullPath error:nil];
                    NSDate *mtime = attrs[NSFileModificationDate] ?: attrs[NSFileCreationDate];
                    if (mtime != nil && [now timeIntervalSinceDate:mtime] >= kLwsmfOrphanStagingSeconds) {
                        [fm removeItemAtPath:fullPath error:nil];
                    }
                }
            }
        });
    });
}

static BOOL LwsmfCheckAvailableDiskSpace(NSString *dirPath, uint64_t fileBytes, BOOL isModMode) {
    uint64_t required = 0;
    if (isModMode) {
        if (fileBytes > (UINT64_MAX - 3ULL) / 5ULL) {
            return NO;
        }
        required = fileBytes + ((fileBytes + 3ULL) / 4ULL);
    } else {
        if (fileBytes > (UINT64_MAX / 5ULL)) {
            return NO;
        }
        required = (fileBytes * 5ULL + 1ULL) / 2ULL;
    }

    NSURL *dirUrl = [NSURL fileURLWithPath:dirPath isDirectory:YES];
    NSNumber *availNum = nil;
    if ([dirUrl getResourceValue:&availNum forKey:NSURLVolumeAvailableCapacityForImportantUsageKey error:nil] && availNum != nil) {
        return [availNum unsignedLongLongValue] >= required;
    }
    if ([dirUrl getResourceValue:&availNum forKey:NSURLVolumeAvailableCapacityKey error:nil] && availNum != nil) {
        return [availNum unsignedLongLongValue] >= required;
    }
    NSDictionary<NSFileAttributeKey, id> *fsAttrs = [[NSFileManager defaultManager] attributesOfFileSystemForPath:dirPath error:nil];
    NSNumber *freeNum = fsAttrs[NSFileSystemFreeSize];
    if (freeNum != nil) {
        return [freeNum unsignedLongLongValue] >= required;
    }
    return NO;
}

static BOOL LwsmfIsZipMagic(const uint8_t *header, size_t headerLen) {
    if (header == nullptr || headerLen < 4 || header[0] != 'P' || header[1] != 'K') {
        return NO;
    }
    return (header[2] == 0x03 && header[3] == 0x04)
        || (header[2] == 0x05 && header[3] == 0x06)
        || (header[2] == 0x07 && header[3] == 0x08);
}

static NSString *LwsmfDetectMagic(const uint8_t *header, size_t headerLen, uint64_t totalRead, NSString *fileName) {
    if (header == nullptr || headerLen == 0 || totalRead == 0) {
        return @"unknown";
    }

    if (LwsmfIsZipMagic(header, headerLen)) {
        return @"zip";
    }

    size_t pos = 0;
    if (headerLen >= 3 && header[0] == 0xEF && header[1] == 0xBB && header[2] == 0xBF) {
        pos = 3;
    }
    while (pos < headerLen && (header[pos] == ' ' || header[pos] == '\t' || header[pos] == '\r' || header[pos] == '\n')) {
        pos++;
    }
    if (pos < headerLen && (header[pos] == '{' || header[pos] == '[')) {
        return @"json_text";
    }

    if (totalRead > 0x15 && headerLen > 0x15) {
        uint8_t dec[64];
        size_t decLen = headerLen < sizeof(dec) ? headerLen : sizeof(dec);
        memcpy(dec, header, decLen);
        const uint32_t seeds[3] = { dec[0], dec[3], dec[9] };
        const size_t steps[3] = { 1, 2, 5 };
        for (int pass = 0; pass < 3; pass++) {
            uint32_t state = seeds[pass];
            size_t step = steps[pass];
            for (size_t at = 0x14; at < decLen; at += step) {
                state = state * 214013u + 2531011u;
                uint32_t rnd = (state >> 16) & 0x7FFFu;
                dec[at] ^= (uint8_t)((rnd >> 12) & 0xFFu);
            }
        }
        if (dec[0x14] == 0x19) {
            if (decLen < 0x17) {
                return @"wolf_sav";
            }
            uint16_t nameLen = (uint16_t)(dec[0x15] | ((uint16_t)dec[0x16] << 8));
            if (nameLen <= 1024) {
                return @"wolf_sav";
            }
        }
    }

    if (pos < headerLen) {
        BOOL allBase64 = YES;
        size_t nonWsCount = 0;
        for (size_t i = pos; i < headerLen; i++) {
            uint8_t c = header[i];
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n') {
                continue;
            }
            BOOL isB64 = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
                || c == '+' || c == '/' || c == '=';
            if (!isB64) {
                allBase64 = NO;
                break;
            }
            nonWsCount++;
        }
        if (allBase64 && nonWsCount > 0) {
            NSString *ext = fileName.pathExtension.lowercaseString ?: @"";
            BOOL startsLzJson = (pos + 1 < headerLen && header[pos] == 'N' &&
                (header[pos + 1] == '4' || header[pos + 1] == 'o'));
            if ([ext isEqualToString:@"rpgsave"] || startsLzJson) {
                return @"hbox_rpgsave";
            }
        }
    }

    return @"unknown";
}

static NSString *LwsmfUniqueNameInDir(NSString *dirPath, NSString *baseName) {
    NSFileManager *fm = [NSFileManager defaultManager];
    NSString *candidate = baseName;
    if (![fm fileExistsAtPath:[dirPath stringByAppendingPathComponent:candidate]]) {
        return candidate;
    }
    NSString *ext = baseName.pathExtension;
    NSString *stem = [baseName stringByDeletingPathExtension];
    for (int i = 1; i <= 1000; i++) {
        candidate = (ext.length > 0)
            ? [NSString stringWithFormat:@"%@_%d.%@", stem, i, ext]
            : [NSString stringWithFormat:@"%@_%d", stem, i];
        if (![fm fileExistsAtPath:[dirPath stringByAppendingPathComponent:candidate]]) {
            return candidate;
        }
    }
    return [NSString stringWithFormat:@"%@_%@", NSUUID.UUID.UUIDString.lowercaseString, baseName];
}

static BOOL LwsmfShouldSkipDuplicateUrl(NSURL *url) {
    NSString *key = url.absoluteString ?: url.path;
    if (key == nil || key.length == 0) {
        return YES;
    }
    NSTimeInterval now = [[NSProcessInfo processInfo] systemUptime];
    @synchronized(LwsmfStagingLock()) {
        if (sRecentHandledUrls == nil) {
            sRecentHandledUrls = [NSMutableDictionary dictionary];
        }
        NSArray<NSString *> *existingKeys = [sRecentHandledUrls allKeys];
        for (NSString *k in existingKeys) {
            NSTimeInterval prev = [sRecentHandledUrls[k] doubleValue];
            if ((now - prev) > kLwsmfUrlDedupWindowSeconds) {
                [sRecentHandledUrls removeObjectForKey:k];
            }
        }
        NSNumber *lastSeen = sRecentHandledUrls[key];
        if (lastSeen != nil && (now - [lastSeen doubleValue]) <= kLwsmfUrlDedupWindowSeconds) {
            return YES;
        }
        sRecentHandledUrls[key] = @(now);
        return NO;
    }
}

static NSString *LwsmfRedactIosSandboxPaths(NSString *raw) {
    if (raw == nil || raw.length == 0) {
        return nil;
    }
    NSString *redacted = raw;
    NSArray<NSArray<NSString *> *> *rules = @[
        @[ @"/(?:private/)?var/mobile/Containers/Data/Application/[0-9A-Fa-f-]+", @"<APP_DIR>" ],
        @[ @"/(?:private/)?var/mobile/Containers/Shared/AppGroup/[0-9A-Fa-f-]+", @"<APP_GROUP>" ],
        @[ @"/(?:Users|home)/[^/\\s\"'<>|]+", @"<USER_DIR>" ],
    ];
    for (NSArray<NSString *> *rule in rules) {
        NSRegularExpression *rx = [NSRegularExpression regularExpressionWithPattern:rule[0]
                                                                           options:NSRegularExpressionCaseInsensitive
                                                                             error:nil];
        if (rx != nil) {
            redacted = [rx stringByReplacingMatchesInString:redacted
                                                    options:0
                                                      range:NSMakeRange(0, redacted.length)
                                               withTemplate:rule[1]];
        }
    }
    return redacted;
}

struct LwsmfStreamCopyResult {
    BOOL ok = NO;
    BOOL zeroBytes = NO;
    BOOL batchLimitExceeded = NO;
    uint64_t totalRead = 0;
    uint8_t header[64] = {};
    size_t headerLen = 0;
    uint8_t sha256[CC_SHA256_DIGEST_LENGTH] = {};
    NSString *resolvedSrcPath = nil;
    NSString *failureReason = nil;
};

static BOOL LwsmfStreamCopyLocalFile(
    NSString *srcPath,
    NSString *destPath,
    NSString *destParentDir,
    NSString *displayLabel,
    NSString *canonicalStagingRoot,
    NSString *canonicalLibraryDir,
    NSString *canonicalDocumentsDir,
    NSString *canonicalInboxDir,
    NSString *canonicalForbiddenDestRoot,
    uint64_t maxAllowedBytes,
    BOOL computeSha256,
    LwsmfStreamCopyResult *outResult,
    BOOL isModMode = NO)
{
    uint64_t singleMaxBytes = isModMode ? kLwsmfMaxModImportBytes : kLwsmfMaxImportBytes;
    if (srcPath == nil || srcPath.length == 0 || destPath == nil || destPath.length == 0) {
        if (outResult != nullptr) {
            outResult->failureReason = @"源文件或目标路径无效";
        }
        return NO;
    }

    int srcFd = open(srcPath.fileSystemRepresentation, O_RDONLY | O_NOFOLLOW | O_NONBLOCK);
    if (srcFd < 0) {
        if (outResult != nullptr) {
            outResult->failureReason = [NSString stringWithFormat:@"无法读取所选文件流：%@", displayLabel];
        }
        return NO;
    }

    struct stat st {};
    if (fstat(srcFd, &st) != 0 || !S_ISREG(st.st_mode)) {
        close(srcFd);
        if (outResult != nullptr) {
            outResult->failureReason = [NSString stringWithFormat:@"所选项目不是常规文件：%@", displayLabel];
        }
        return NO;
    }

    if (st.st_size <= 0) {
        close(srcFd);
        if (outResult != nullptr) {
            outResult->zeroBytes = YES;
            outResult->failureReason = [NSString stringWithFormat:@"所选文件为空（0 字节）：%@", displayLabel];
        }
        return NO;
    }

    uint64_t fileBytes = (uint64_t)st.st_size;
    if (fileBytes > singleMaxBytes) {
        close(srcFd);
        if (outResult != nullptr) {
            uint64_t maxMiB = singleMaxBytes / (1024ULL * 1024ULL);
            outResult->failureReason = [NSString stringWithFormat:@"文件超过 %llu MiB 上限：%@",
                (unsigned long long)maxMiB, displayLabel];
        }
        return NO;
    }
    if (fileBytes > maxAllowedBytes) {
        close(srcFd);
        if (outResult != nullptr) {
            outResult->batchLimitExceeded = YES;
            uint64_t maxMiB = maxAllowedBytes / (1024ULL * 1024ULL);
            outResult->failureReason = [NSString stringWithFormat:@"文件超过 %llu MiB 上限：%@",
                (unsigned long long)maxMiB, displayLabel];
        }
        return NO;
    }

    char fdPathBuf[PATH_MAX] = {};
    if (fcntl(srcFd, F_GETPATH, fdPathBuf) != 0) {
        close(srcFd);
        if (outResult != nullptr) {
            outResult->failureReason = [NSString stringWithFormat:@"failed to resolve descriptor path for %@", displayLabel];
        }
        return NO;
    }
    NSString *resolvedSrc = LwsmfNormalizeVarPrefix([NSString stringWithUTF8String:fdPathBuf]);
    if (resolvedSrc == nil || resolvedSrc.length == 0) {
        close(srcFd);
        if (outResult != nullptr) {
            outResult->failureReason = [NSString stringWithFormat:@"invalid descriptor path for %@", displayLabel];
        }
        return NO;
    }

    if (LwsmfPathEqualsOrInsideDir(resolvedSrc, canonicalStagingRoot)) {
        close(srcFd);
        if (outResult != nullptr) {
            outResult->failureReason = @"rejected self-staging url";
        }
        return NO;
    }
    if (LwsmfPathEqualsOrInsideDir(resolvedSrc, canonicalLibraryDir)) {
        close(srcFd);
        if (outResult != nullptr) {
            outResult->failureReason = @"rejected self-library sandbox url";
        }
        return NO;
    }
    if (LwsmfPathEqualsOrInsideDir(resolvedSrc, canonicalDocumentsDir) &&
        !LwsmfPathEqualsOrInsideDir(resolvedSrc, canonicalInboxDir)) {
        close(srcFd);
        if (outResult != nullptr) {
            outResult->failureReason = @"rejected self-documents sandbox url";
        }
        return NO;
    }
    if (LwsmfPathEqualsOrInsideDir(resolvedSrc, canonicalForbiddenDestRoot)) {
        close(srcFd);
        if (outResult != nullptr) {
            outResult->failureReason = @"rejected destination self-reference";
        }
        return NO;
    }

    if (!LwsmfCheckAvailableDiskSpace(destParentDir, fileBytes, isModMode)) {
        close(srcFd);
        if (outResult != nullptr) {
            outResult->failureReason = isModMode
                ? @"可用存储空间不足（需 >= 1.25 倍文件大小）"
                : @"可用存储空间不足（需 >= 2.5 倍文件大小）";
        }
        return NO;
    }

    int dstFd = open(destPath.fileSystemRepresentation, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW, 0600);
    if (dstFd < 0) {
        close(srcFd);
        if (outResult != nullptr) {
            outResult->failureReason = [NSString stringWithFormat:@"failed to create staging file for %@", displayLabel];
        }
        return NO;
    }

    uint8_t *chunk = (uint8_t *)malloc(kLwsmfStreamChunkBytes);
    if (chunk == nullptr) {
        close(srcFd);
        close(dstFd);
        unlink(destPath.fileSystemRepresentation);
        if (outResult != nullptr) {
            outResult->failureReason = @"out of memory allocating stream buffer";
        }
        return NO;
    }

    CC_SHA256_CTX shaCtx;
    if (computeSha256) {
        CC_SHA256_Init(&shaCtx);
    }
    uint8_t header[64] = {};
    size_t headerLen = 0;
    uint64_t totalRead = 0;
    uint64_t hardLimit = singleMaxBytes;
    BOOL limitResolved = NO;
    BOOL streamOk = YES;
    NSString *failReason = nil;

    while (true) {
        ssize_t nread = read(srcFd, chunk, kLwsmfStreamChunkBytes);
        if (nread < 0) {
            if (errno == EINTR) {
                continue;
            }
            streamOk = NO;
            failReason = [NSString stringWithFormat:@"failed to read source stream for %@", displayLabel];
            break;
        }
        if (nread == 0) {
            break;
        }

        if (headerLen < sizeof(header)) {
            size_t toCopy = sizeof(header) - headerLen;
            if ((size_t)nread < toCopy) {
                toCopy = (size_t)nread;
            }
            memcpy(header + headerLen, chunk, toCopy);
            headerLen += toCopy;
        }

        if (!limitResolved && headerLen >= 4) {
            if (isModMode) {
                if (!LwsmfIsZipMagic(header, headerLen)) {
                    streamOk = NO;
                    failReason = [NSString stringWithFormat:@"不是有效的 .zip 压缩包：%@", displayLabel];
                    break;
                }
                hardLimit = kLwsmfMaxModImportBytes;
            } else {
                hardLimit = LwsmfIsZipMagic(header, headerLen) ? kLwsmfMaxImportBytes : kLwsmfMaxSingleSaveBytes;
            }
            limitResolved = YES;
            if (fileBytes > hardLimit) {
                streamOk = NO;
                uint64_t maxMiB = hardLimit / (1024ULL * 1024ULL);
                failReason = [NSString stringWithFormat:@"文件超过 %llu MiB 上限：%@",
                    (unsigned long long)maxMiB, displayLabel];
                break;
            }
        }

        totalRead += (uint64_t)nread;
        if (totalRead > maxAllowedBytes) {
            if (outResult != nullptr) {
                outResult->batchLimitExceeded = YES;
            }
            streamOk = NO;
            uint64_t batchMiB = maxAllowedBytes / (1024ULL * 1024ULL);
            failReason = [NSString stringWithFormat:@"batch cumulative size exceeded %llu MiB limit: %@",
                (unsigned long long)batchMiB, displayLabel];
            break;
        }
        if (totalRead > hardLimit) {
            streamOk = NO;
            failReason = [NSString stringWithFormat:@"stream exceeded size limit (%llu bytes): %@",
                (unsigned long long)hardLimit, displayLabel];
            break;
        }

        if (computeSha256) {
            CC_SHA256_Update(&shaCtx, chunk, (CC_LONG)nread);
        }

        const uint8_t *wptr = chunk;
        size_t wrem = (size_t)nread;
        while (wrem > 0) {
            ssize_t nwritten = write(dstFd, wptr, wrem);
            if (nwritten < 0) {
                if (errno == EINTR) {
                    continue;
                }
                streamOk = NO;
                failReason = [NSString stringWithFormat:@"failed to write staging file for %@", displayLabel];
                break;
            }
            wptr += nwritten;
            wrem -= (size_t)nwritten;
        }
        if (!streamOk) {
            break;
        }
    }

    free(chunk);
    close(srcFd);
    if (streamOk && totalRead > 0 && fsync(dstFd) != 0) {
        streamOk = NO;
        failReason = [NSString stringWithFormat:@"failed to flush staged file for %@", displayLabel];
    }
    close(dstFd);

    if (!streamOk || totalRead == 0) {
        unlink(destPath.fileSystemRepresentation);
        if (outResult != nullptr) {
            outResult->zeroBytes = (totalRead == 0 && streamOk);
            outResult->failureReason = (totalRead == 0 && streamOk)
                ? [NSString stringWithFormat:@"rejected empty file: %@", displayLabel]
                : failReason;
        }
        return NO;
    }

    if (outResult != nullptr) {
        outResult->ok = YES;
        outResult->totalRead = totalRead;
        outResult->headerLen = headerLen;
        if (headerLen > 0) {
            memcpy(outResult->header, header, headerLen);
        }
        if (computeSha256) {
            CC_SHA256_Final(outResult->sha256, &shaCtx);
        }
        outResult->resolvedSrcPath = resolvedSrc;
    }
    return YES;
}

static BOOL LwsmfStreamStageSingleUrl(
    NSURL *sourceUrl,
    NSString *batchDir,
    NSString *canonicalBatchDir,
    NSString *canonicalStagingRoot,
    NSString *canonicalLibraryDir,
    NSString *canonicalDocumentsDir,
    NSString *canonicalInboxDir,
    uint64_t *inOutBatchBytes,
    BOOL *outBatchLimitExceeded,
    NSMutableArray<NSDictionary *> *stagedFiles,
    NSMutableArray<NSString *> *inboxPathsToClean,
    NSMutableArray<NSString *> *warnings)
{
    NSFileCoordinator *coordinator = [[NSFileCoordinator alloc] initWithFilePresenter:nil];
    __block NSError *coordErr = nil;
    __block BOOL stagedOk = NO;

    [coordinator coordinateReadingItemAtURL:sourceUrl
                                  options:0
                                    error:&coordErr
                               byAccessor:^(NSURL *newURL) {
        NSNumber *isDirNum = nil;
        if ([newURL getResourceValue:&isDirNum forKey:NSURLIsDirectoryKey error:nil] && [isDirNum boolValue]) {
            [warnings addObject:@"skipped directory url"];
            return;
        }

        NSString *srcPath = newURL.path;
        if (srcPath == nil || srcPath.length == 0) {
            [warnings addObject:@"skipped url without local path"];
            return;
        }

        NSString *declaredMime = @"application/octet-stream";
        UTType *utType = nil;
        if ([newURL getResourceValue:&utType forKey:NSURLContentTypeKey error:nil] && utType != nil) {
            if (utType.preferredMIMEType != nil && utType.preferredMIMEType.length > 0) {
                declaredMime = utType.preferredMIMEType;
            }
        }

        NSString *rawName = newURL.lastPathComponent ?: sourceUrl.lastPathComponent;
        NSString *safeBase = LwsmfSanitizeFilename(rawName, @"imported_file");
        NSString *uniqueName = LwsmfUniqueNameInDir(batchDir, safeBase);
        if ([uniqueName containsString:@"/"] || [uniqueName containsString:@"\\"] || [uniqueName containsString:@".."]) {
            [warnings addObject:@"rejected unsafe filename"];
            return;
        }

        NSString *destPath = [batchDir stringByAppendingPathComponent:uniqueName];
        NSString *destParentCanon = LwsmfCanonicalizePath(destPath.stringByDeletingLastPathComponent);
        if (destParentCanon == nil || ![destParentCanon isEqualToString:canonicalBatchDir]) {
            [warnings addObject:@"rejected path traversal target"];
            return;
        }

        uint64_t currentBatchBytes = (inOutBatchBytes != nullptr) ? *inOutBatchBytes : 0ULL;
        uint64_t remainingBatchBudget = (kLwsmfMaxBatchBytes > currentBatchBytes)
            ? (kLwsmfMaxBatchBytes - currentBatchBytes)
            : 0ULL;
        if (remainingBatchBudget == 0ULL) {
            if (outBatchLimitExceeded != nullptr) {
                *outBatchLimitExceeded = YES;
            }
            [warnings addObject:[NSString stringWithFormat:@"batch cumulative size exceeded 256 MiB limit: %@", uniqueName]];
            return;
        }

        LwsmfStreamCopyResult copyRes;
        if (!LwsmfStreamCopyLocalFile(
                srcPath,
                destPath,
                batchDir,
                uniqueName,
                canonicalStagingRoot,
                canonicalLibraryDir,
                canonicalDocumentsDir,
                canonicalInboxDir,
                canonicalBatchDir,
                remainingBatchBudget,
                YES,
                &copyRes)) {
            if (copyRes.batchLimitExceeded && outBatchLimitExceeded != nullptr) {
                *outBatchLimitExceeded = YES;
            }
            if (copyRes.failureReason != nil) {
                [warnings addObject:copyRes.failureReason];
            }
            return;
        }

        NSString *destCanon = LwsmfCanonicalizePath(destPath);
        if (destCanon == nil || ![destCanon hasPrefix:[canonicalBatchDir stringByAppendingString:@"/"]]) {
            unlink(destPath.fileSystemRepresentation);
            [warnings addObject:@"canonical staging path invariant failed"];
            return;
        }

        NSMutableString *shaHex = [NSMutableString stringWithCapacity:CC_SHA256_DIGEST_LENGTH * 2];
        for (int i = 0; i < CC_SHA256_DIGEST_LENGTH; i++) {
            [shaHex appendFormat:@"%02x", copyRes.sha256[i]];
        }

        NSString *magic = LwsmfDetectMagic(copyRes.header, copyRes.headerLen, copyRes.totalRead, uniqueName);
        [stagedFiles addObject:@{
            @"staging_path": destCanon,
            @"display_name": uniqueName,
            @"declared_mime": declaredMime,
            @"detected_magic": magic,
            @"size_bytes": @(copyRes.totalRead),
            @"sha256": shaHex,
        }];
        if (inOutBatchBytes != nullptr) {
            *inOutBatchBytes += copyRes.totalRead;
        }
        stagedOk = YES;

        // Record /Documents/Inbox/ copies for cleanup only after the full batch commits.
        if (inboxPathsToClean != nil && canonicalInboxDir != nil && copyRes.resolvedSrcPath != nil &&
            LwsmfPathEqualsOrInsideDir(copyRes.resolvedSrcPath, canonicalInboxDir) &&
            ![copyRes.resolvedSrcPath isEqualToString:canonicalInboxDir]) {
            [inboxPathsToClean addObject:copyRes.resolvedSrcPath];
        }
    }];

    if (coordErr != nil && !stagedOk) {
        NSString *safeDomain = coordErr.domain.length > 0 ? coordErr.domain : @"NSError";
        NSString *safeDesc = LwsmfRedactIosSandboxPaths(coordErr.localizedDescription);
        if (safeDesc != nil && safeDesc.length > 0) {
            [warnings addObject:[NSString stringWithFormat:@"file coordination failed (%@:%ld): %@",
                safeDomain, (long)coordErr.code, safeDesc]];
        } else {
            [warnings addObject:[NSString stringWithFormat:@"file coordination failed (%@:%ld)",
                safeDomain, (long)coordErr.code]];
        }
    }
    return stagedOk;
}

static void LwsmfRecordOpenUrlError(NSString *reason) {
    if (reason == nil || reason.length == 0) {
        return;
    }
    NSString *redacted = LwsmfRedactIosSandboxPaths(reason) ?: reason;
    @synchronized(LwsmfPickerLock()) {
        // Preserve active picker flows and any unpolled picker result.
        if (sActive || sResultReady) {
            return;
        }
        sResultStatus = 2;
        sResultPath = @"";
        sResultError = redacted;
        sResultReady = YES;
    }
}

static void LwsmfHandleOpenURLs(NSArray<NSURL *> *urls, BOOL isColdStart) {
    if (urls == nil || urls.count == 0) {
        return;
    }

    LwsmfScheduleStagingOrphanCleanupOnce();

    NSMutableArray<NSDictionary *> *accepted = [NSMutableArray array];
    NSMutableArray<NSString *> *initialWarnings = [NSMutableArray array];
    for (NSURL *url in urls) {
        if (![url isKindOfClass:[NSURL class]] || !url.isFileURL) {
            continue;
        }
        if (LwsmfShouldSkipDuplicateUrl(url)) {
            continue;
        }
        if (accepted.count >= kLwsmfMaxBatchFiles) {
            [initialWarnings addObject:@"batch truncated at 20 files limit"];
            break;
        }
        BOOL scoped = [url startAccessingSecurityScopedResource];
        [accepted addObject:@{
            @"url": url,
            @"scoped": @(scoped),
        }];
    }

    if (accepted.count == 0) {
        return;
    }

    dispatch_async(LwsmfStagingWorkQueue(), ^{
        @autoreleasepool {
            @try {
                NSString *stagingRoot = LwsmfStagingRootDir();
                if (stagingRoot == nil || stagingRoot.length == 0) {
                    LwsmfRecordOpenUrlError(@"无法访问导入暂存根目录");
                    return;
                }
                NSFileManager *fm = [[NSFileManager alloc] init];
                if (![fm createDirectoryAtPath:stagingRoot withIntermediateDirectories:YES attributes:nil error:nil]) {
                    LwsmfRecordOpenUrlError(@"无法创建导入暂存根目录");
                    return;
                }
                NSString *canonicalStagingRoot = LwsmfCanonicalizePath(stagingRoot);
                NSString *canonicalLibraryDir = LwsmfCanonicalLibraryDir();
                NSString *canonicalDocumentsDir = LwsmfCanonicalDocumentsDir();
                NSString *canonicalInboxDir = LwsmfDocumentsInboxDir();

                NSString *batchId = NSUUID.UUID.UUIDString.lowercaseString;
                NSString *batchDir = [stagingRoot stringByAppendingPathComponent:batchId];
                if (![fm createDirectoryAtPath:batchDir withIntermediateDirectories:YES attributes:nil error:nil]) {
                    LwsmfRecordOpenUrlError(@"无法创建导入暂存目录");
                    return;
                }
                NSString *canonicalBatchDir = LwsmfCanonicalizePath(batchDir);
                if (canonicalBatchDir == nil) {
                    [fm removeItemAtPath:batchDir error:nil];
                    LwsmfRecordOpenUrlError(@"解析导入暂存目录路径失败");
                    return;
                }

                NSMutableArray<NSDictionary *> *stagedFiles = [NSMutableArray array];
                NSMutableArray<NSString *> *inboxPathsToClean = [NSMutableArray array];
                NSMutableArray<NSString *> *warnings = [NSMutableArray arrayWithArray:initialWarnings];
                uint64_t batchBytes = 0ULL;
                BOOL batchLimitExceeded = NO;
                for (NSDictionary *item in accepted) {
                    NSURL *url = item[@"url"];
                    LwsmfStreamStageSingleUrl(
                        url,
                        batchDir,
                        canonicalBatchDir,
                        canonicalStagingRoot,
                        canonicalLibraryDir,
                        canonicalDocumentsDir,
                        canonicalInboxDir,
                        &batchBytes,
                        &batchLimitExceeded,
                        stagedFiles,
                        inboxPathsToClean,
                        warnings);
                    if (batchLimitExceeded) {
                        break;
                    }
                }

                if (batchLimitExceeded || stagedFiles.count == 0) {
                    [fm removeItemAtPath:batchDir error:nil];
                    NSString *reason = batchLimitExceeded
                        ? (warnings.lastObject ?: @"导入批次超出 256 MiB 上限")
                        : (warnings.firstObject ?: @"所选文件未通过安全校验");
                    LwsmfRecordOpenUrlError(reason);
                    return;
                }

                NSDictionary *batchPayload = @{
                    @"schema_version": @(1),
                    @"batch_id": batchId,
                    @"source": isColdStart ? @"ios_open_in_cold" : @"ios_open_in_warm",
                    @"timestamp_utc_ms": @((int64_t)([[NSDate date] timeIntervalSince1970] * 1000.0)),
                    @"files": stagedFiles,
                    @"warnings": warnings,
                };

                BOOL batchCommitted = NO;
                NSString *commitError = nil;
                @synchronized(LwsmfStagingLock()) {
                    if (LwsmfLoadPendingBatchesLocked()) {
                        uint64_t totalStagingBytes = LwsmfComputeDirectoryBytes(stagingRoot);
                        BOOL withinBatchCap = (sPendingBatches.count < kLwsmfMaxPendingBatches);
                        BOOL withinByteCap = (totalStagingBytes <= kLwsmfMaxTotalStagingBytes);
                        if (withinBatchCap && withinByteCap) {
                            [sPendingBatches addObject:batchPayload];
                            if (LwsmfSavePendingBatchesLocked()) {
                                batchCommitted = YES;
                            } else {
                                [sPendingBatches removeLastObject];
                                [fm removeItemAtPath:batchDir error:nil];
                                commitError = @"写入待导入队列失败";
                            }
                        } else {
                            [fm removeItemAtPath:batchDir error:nil];
                            commitError = !withinBatchCap
                                ? [NSString stringWithFormat:@"待处理导入队列已达上限（最多 %lu 批）", (unsigned long)kLwsmfMaxPendingBatches]
                                : [NSString stringWithFormat:@"暂存空间总占用超出 %llu MiB 上限", (unsigned long long)(kLwsmfMaxTotalStagingBytes / (1024ULL * 1024ULL))];
                        }
                    } else {
                        [fm removeItemAtPath:batchDir error:nil];
                        commitError = @"读取待导入队列失败";
                    }
                }
                if (batchCommitted) {
                    for (NSString *inboxPath in inboxPathsToClean) {
                        [fm removeItemAtPath:inboxPath error:nil];
                    }
                } else if (commitError != nil) {
                    LwsmfRecordOpenUrlError(commitError);
                }
            } @catch (NSException *ex) {
                LwsmfRecordOpenUrlError(ex.reason ?: @"处理外部打开文件时发生异常");
            } @finally {
                for (NSDictionary *item in accepted) {
                    if ([item[@"scoped"] boolValue]) {
                        NSURL *url = item[@"url"];
                        [url stopAccessingSecurityScopedResource];
                    }
                }
            }
        }
    });
}

static NSString *LwsmfMethodKey(Class cls, SEL sel) {
    return [NSString stringWithFormat:@"%p:%s", (__bridge void *)cls, sel_getName(sel)];
}

static IMP LwsmfFindOriginalImpForClass(Class hookedCls, SEL _cmd) {
    if (hookedCls == Nil || _cmd == nullptr) {
        return nullptr;
    }
    @synchronized(LwsmfHookLock()) {
        if (sOriginalImps == nil) {
            return nullptr;
        }
        NSValue *val = sOriginalImps[LwsmfMethodKey(hookedCls, _cmd)];
        return val != nil ? (IMP)[val pointerValue] : nullptr;
    }
}

static void LwsmfInstallMethodHook(
    Class cls,
    SEL sel,
    IMP (^impFactory)(Class hookedCls, SEL targetSel),
    const char *fallbackTypes)
{
    if (cls == Nil || sel == nullptr || impFactory == nil) {
        return;
    }
    @synchronized(LwsmfHookLock()) {
        if (sHookedClassSelectors == nil) {
            sHookedClassSelectors = [NSMutableSet set];
        }
        if (sOriginalImps == nil) {
            sOriginalImps = [NSMutableDictionary dictionary];
        }
        NSString *key = LwsmfMethodKey(cls, sel);
        if ([sHookedClassSelectors containsObject:key]) {
            return;
        }
        IMP newImp = impFactory(cls, sel);
        if (newImp == nullptr) {
            return;
        }
        [sHookedClassSelectors addObject:key];

        Method m = class_getInstanceMethod(cls, sel);
        const char *encoding = (m != nullptr) ? method_getTypeEncoding(m) : fallbackTypes;
        if (class_addMethod(cls, sel, newImp, encoding)) {
            if (m != nullptr) {
                IMP superImp = method_getImplementation(m);
                if (superImp != nullptr && superImp != newImp) {
                    sOriginalImps[key] = [NSValue valueWithPointer:(const void *)superImp];
                }
            }
        } else if (m != nullptr) {
            IMP origImp = method_setImplementation(m, newImp);
            if (origImp != nullptr && origImp != newImp) {
                sOriginalImps[key] = [NSValue valueWithPointer:(const void *)origImp];
            }
        }
    }
}

static void LwsmfHookApplicationDelegate(id delegate) {
    if (delegate == nil) {
        return;
    }
    Class cls = [delegate class];
    LwsmfInstallMethodHook(
        cls,
        @selector(application:didFinishLaunchingWithOptions:),
        ^IMP(Class hookedCls, SEL targetSel) {
            return imp_implementationWithBlock(^BOOL(id receiver, UIApplication *application, NSDictionary *launchOptions) {
                LwsmfRefreshCachedMaxRefreshRateOnMain();
                id launchUrl = launchOptions[UIApplicationLaunchOptionsURLKey];
                if ([launchUrl isKindOfClass:[NSURL class]]) {
                    lwsmf_ios_handle_open_url((NSURL *)launchUrl, YES);
                }
                IMP orig = LwsmfFindOriginalImpForClass(hookedCls, targetSel);
                if (orig != nullptr) {
                    return ((BOOL (*)(id, SEL, UIApplication *, NSDictionary *))orig)(receiver, targetSel, application, launchOptions);
                }
                return YES;
            });
        },
        "B@:@@");
    LwsmfInstallMethodHook(
        cls,
        @selector(application:openURL:options:),
        ^IMP(Class hookedCls, SEL targetSel) {
            return imp_implementationWithBlock(^BOOL(id receiver, UIApplication *app, NSURL *url, NSDictionary<UIApplicationOpenURLOptionsKey, id> *options) {
                if ([url isKindOfClass:[NSURL class]]) {
                    lwsmf_ios_handle_open_url(url, NO);
                }
                IMP orig = LwsmfFindOriginalImpForClass(hookedCls, targetSel);
                if (orig != nullptr) {
                    return ((BOOL (*)(id, SEL, UIApplication *, NSURL *, NSDictionary *))orig)(receiver, targetSel, app, url, options);
                }
                return YES;
            });
        },
        "B@:@@@");
}

static void LwsmfHookSceneDelegate(id delegate) {
    if (delegate == nil) {
        return;
    }
    Class cls = [delegate class];
    LwsmfInstallMethodHook(
        cls,
        @selector(scene:willConnectToSession:options:),
        ^IMP(Class hookedCls, SEL targetSel) {
            return imp_implementationWithBlock(^void(id receiver, UIScene *scene, UISceneSession *session, UISceneConnectionOptions *connectionOptions) {
                if (connectionOptions != nil && connectionOptions.URLContexts.count > 0) {
                    NSMutableArray<NSURL *> *urls = [NSMutableArray arrayWithCapacity:connectionOptions.URLContexts.count];
                    for (UIOpenURLContext *ctx in connectionOptions.URLContexts) {
                        if (ctx.URL != nil) {
                            [urls addObject:ctx.URL];
                        }
                    }
                    LwsmfHandleOpenURLs(urls, YES);
                }
                IMP orig = LwsmfFindOriginalImpForClass(hookedCls, targetSel);
                if (orig != nullptr) {
                    ((void (*)(id, SEL, UIScene *, UISceneSession *, UISceneConnectionOptions *))orig)(
                        receiver, targetSel, scene, session, connectionOptions);
                }
            });
        },
        "v@:@@@");
    LwsmfInstallMethodHook(
        cls,
        @selector(scene:openURLContexts:),
        ^IMP(Class hookedCls, SEL targetSel) {
            return imp_implementationWithBlock(^void(id receiver, UIScene *scene, NSSet<UIOpenURLContext *> *URLContexts) {
                if (URLContexts != nil && URLContexts.count > 0) {
                    NSMutableArray<NSURL *> *urls = [NSMutableArray arrayWithCapacity:URLContexts.count];
                    for (UIOpenURLContext *ctx in URLContexts) {
                        if (ctx.URL != nil) {
                            [urls addObject:ctx.URL];
                        }
                    }
                    LwsmfHandleOpenURLs(urls, NO);
                }
                IMP orig = LwsmfFindOriginalImpForClass(hookedCls, targetSel);
                if (orig != nullptr) {
                    ((void (*)(id, SEL, UIScene *, NSSet<UIOpenURLContext *> *))orig)(receiver, targetSel, scene, URLContexts);
                }
            });
        },
        "v@:@@");
}

static UIViewController *LwsmfFindRootViewController() {
    UIApplication *app = [UIApplication sharedApplication];
    if (app == nil) {
        return nil;
    }

    UIViewController *fallbackRoot = nil;
    for (UIScene *scene in app.connectedScenes) {
        if (![scene isKindOfClass:[UIWindowScene class]]) {
            continue;
        }
        UIWindowScene *windowScene = (UIWindowScene *)scene;
        BOOL isForegroundActive = (scene.activationState == UISceneActivationStateForegroundActive);
        for (UIWindow *window in windowScene.windows) {
            if (window.rootViewController == nil) {
                continue;
            }
            if (isForegroundActive && window.isKeyWindow) {
                return window.rootViewController;
            }
            if (fallbackRoot == nil || window.isKeyWindow) {
                fallbackRoot = window.rootViewController;
            }
        }
    }
    if (fallbackRoot != nil) {
        return fallbackRoot;
    }

#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
    if (app.keyWindow.rootViewController != nil) {
        return app.keyWindow.rootViewController;
    }
    for (UIWindow *window in app.windows) {
        if (window.rootViewController != nil) {
            return window.rootViewController;
        }
    }
#pragma clang diagnostic pop
    return nil;
}

static UIViewController *LwsmfTopViewController() {
    UIViewController *top = LwsmfFindRootViewController();
    while (top.presentedViewController != nil && !top.presentedViewController.isBeingDismissed) {
        top = top.presentedViewController;
    }
    return top;
}

static BOOL LwsmfCanPresentFrom(UIViewController *topVC) {
    return topVC != nil
        && topVC.viewIfLoaded.window != nil
        && topVC.presentedViewController == nil
        && !topVC.isBeingDismissed;
}

static void LwsmfRemoveDirBestEffort(NSString *dirPath) {
    if (dirPath != nil && dirPath.length > 0) {
        [[NSFileManager defaultManager] removeItemAtPath:dirPath error:nil];
    }
}

static void LwsmfCleanupStagingDirLocked() {
    if (sExportStagingDir != nil) {
        LwsmfRemoveDirBestEffort(sExportStagingDir);
        sExportStagingDir = nil;
    }
}

static void LwsmfCleanupPendingImportDirLocked() {
    if (sPendingImportDir != nil) {
        LwsmfRemoveDirBestEffort(sPendingImportDir);
        sPendingImportDir = nil;
    }
}

static BOOL LwsmfFinishGenerationWithImportDir(
    uint64_t generation,
    int status,
    NSString *path,
    NSString *importDir,
    NSString *errorReason = nil) {
    @synchronized(LwsmfPickerLock()) {
        if (!sActive || sGeneration != generation) {
            return NO;
        }
        LwsmfCleanupStagingDirLocked();
        if (status == 0 && importDir != nil) {
            if (sPendingImportDir != nil && ![sPendingImportDir isEqualToString:importDir]) {
                LwsmfRemoveDirBestEffort(sPendingImportDir);
            }
            sPendingImportDir = importDir;
        } else {
            LwsmfCleanupPendingImportDirLocked();
        }
        sActive = NO;
        sPresentationFinished = NO;
        sImportCopyInFlight = NO;
        sDismissCheckPending = NO;
        sDetachedSinceUptime = 0.0;
        sActiveDelegate = nil;
        sActivePicker = nil;
        sPresentingRoot = nil;
        sResultStatus = status;
        sResultPath = path ?: @"";
        sResultError = (status == 2 && errorReason != nil) ? errorReason : @"";
        sResultReady = YES;
        return YES;
    }
}

static void LwsmfFinishGeneration(uint64_t generation, int status, NSString *path, NSString *errorReason = nil) {
    LwsmfFinishGenerationWithImportDir(generation, status, path, nil, errorReason);
}

static void LwsmfSchedulePresentWatchdog(uint64_t gen, UIDocumentPickerViewController *picker) {
    dispatch_after(
        dispatch_time(DISPATCH_TIME_NOW, (int64_t)(kLwsmfPresentWatchdogSeconds * NSEC_PER_SEC)),
        dispatch_get_main_queue(),
        ^{
            @autoreleasepool {
                BOOL shouldFail = NO;
                @synchronized(LwsmfPickerLock()) {
                    if (sActive && sGeneration == gen && !sPresentationFinished && !sImportCopyInFlight && sActivePicker == picker) {
                        if (!picker.isBeingPresented && picker.presentingViewController == nil) {
                            shouldFail = YES;
                        }
                    }
                }
                if (shouldFail) {
                    LwsmfFinishGeneration(
                        gen,
                        2,
                        @"",
                        @"picker presentation timed out or was dismissed before appearing"
                    );
                }
            }
        });
}

// Caller holds any required security-scoped access for pickedUrl.
static BOOL LwsmfValidateImportUrl(NSURL *pickedUrl, BOOL isModMode, NSString **outName, NSString **outError) {
    uint64_t maxBytes = isModMode ? kLwsmfMaxModImportBytes : kLwsmfMaxImportBytes;
    uint64_t maxMiB = maxBytes / (1024ULL * 1024ULL);
    if (pickedUrl == nil || !pickedUrl.isFileURL) {
        if (outError != nullptr) *outError = @"所选项目不是本地文件";
        return NO;
    }
    NSNumber *isDirNum = nil;
    if ([pickedUrl getResourceValue:&isDirNum forKey:NSURLIsDirectoryKey error:nil] && [isDirNum boolValue]) {
        if (outError != nullptr) *outError = @"不能直接选择文件夹，请选择压缩包文件";
        return NO;
    }
    NSFileManager *fm = [NSFileManager defaultManager];
    NSString *path = pickedUrl.path;
    BOOL isDir = NO;
    if (path != nil && [fm fileExistsAtPath:path isDirectory:&isDir] && isDir) {
        if (outError != nullptr) *outError = @"不能直接选择文件夹，请选择压缩包文件";
        return NO;
    }
    uint64_t fileSize = 0;
    NSNumber *sizeNum = nil;
    if ([pickedUrl getResourceValue:&sizeNum forKey:NSURLFileSizeKey error:nil] && sizeNum != nil) {
        fileSize = [sizeNum unsignedLongLongValue];
    } else if (path != nil) {
        NSDictionary<NSFileAttributeKey, id> *attrs = [fm attributesOfItemAtPath:path error:nil];
        NSNumber *attrSize = attrs[NSFileSize];
        if (attrSize == nil) {
            if (outError != nullptr) *outError = @"无法读取所选文件大小";
            return NO;
        }
        fileSize = [attrSize unsignedLongLongValue];
    } else {
        if (outError != nullptr) *outError = @"无法读取所选文件路径";
        return NO;
    }
    if (fileSize == 0) {
        if (outError != nullptr) *outError = @"所选文件为空（0 字节）";
        return NO;
    }
    if (fileSize > maxBytes) {
        if (outError != nullptr) *outError = [NSString stringWithFormat:@"文件超过 %llu MiB 上限", (unsigned long long)maxMiB];
        return NO;
    }
    NSString *tmpRoot = LwsmfNormalizeVarPrefix(NSTemporaryDirectory());
    if (tmpRoot == nil || tmpRoot.length == 0 || !LwsmfCheckAvailableDiskSpace(tmpRoot, fileSize, isModMode)) {
        if (outError != nullptr) {
            *outError = isModMode
                ? @"可用存储空间不足（需 >= 1.25 倍文件大小）"
                : @"可用存储空间不足（需 >= 2.5 倍文件大小）";
        }
        return NO;
    }
    if (outName != nullptr) {
        *outName = LwsmfSanitizeFilename(pickedUrl.lastPathComponent, @"imported_file");
    }
    return YES;
}

static void LwsmfScheduleTempCleanupOnce() {
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        dispatch_async(dispatch_get_global_queue(QOS_CLASS_BACKGROUND, 0), ^{
            @autoreleasepool {
                NSString *tmpRoot = LwsmfNormalizeVarPrefix(NSTemporaryDirectory());
                if (tmpRoot == nil || tmpRoot.length == 0) {
                    return;
                }
                NSFileManager *fm = [[NSFileManager alloc] init];
                NSArray<NSString *> *entries = [fm contentsOfDirectoryAtPath:tmpRoot error:nil];
                if (entries == nil) {
                    return;
                }
                NSDate *now = [NSDate date];
                for (NSString *name in entries) {
                    if (![name hasPrefix:@"Lwsmf-import-"] && ![name hasPrefix:@"Lwsmf-export-src-"]) {
                        continue;
                    }
                    NSString *fullPath = LwsmfNormalizeVarPrefix([tmpRoot stringByAppendingPathComponent:name]);
                    @synchronized(LwsmfPickerLock()) {
                        NSString *pendingNorm = LwsmfNormalizeVarPrefix(sPendingImportDir);
                        NSString *exportNorm = LwsmfNormalizeVarPrefix(sExportStagingDir);
                        if ([fullPath isEqualToString:pendingNorm] || [fullPath isEqualToString:exportNorm]) {
                            continue;
                        }
                    }
                    NSDictionary<NSFileAttributeKey, id> *attrs = [fm attributesOfItemAtPath:fullPath error:nil];
                    NSDate *mtime = attrs[NSFileModificationDate] ?: attrs[NSFileCreationDate];
                    if (mtime != nil && [now timeIntervalSinceDate:mtime] >= kLwsmfExpiredTempSeconds) {
                        [fm removeItemAtPath:fullPath error:nil];
                    }
                }
            }
        });
    });
}

}  // namespace

@interface LwsmfIosUrlHook : NSObject
@end

@implementation LwsmfIosUrlHook

+ (void)load {
    // Hook UIApplication/UIScene setDelegate: early so cold-start and warm-start Open-In URLs
    // are captured regardless of Godot's internal delegate class name.
    LwsmfInstallMethodHook(
        [UIApplication class],
        @selector(setDelegate:),
        ^IMP(Class hookedCls, SEL targetSel) {
            return imp_implementationWithBlock(^void(id receiver, id<UIApplicationDelegate> delegate) {
                LwsmfHookApplicationDelegate(delegate);
                IMP orig = LwsmfFindOriginalImpForClass(hookedCls, targetSel);
                if (orig != nullptr) {
                    ((void (*)(id, SEL, id<UIApplicationDelegate>))orig)(receiver, targetSel, delegate);
                }
            });
        },
        "v@:@");
    Class sceneCls = NSClassFromString(@"UIScene");
    if (sceneCls != Nil) {
        LwsmfInstallMethodHook(
            sceneCls,
            @selector(setDelegate:),
            ^IMP(Class hookedCls, SEL targetSel) {
                return imp_implementationWithBlock(^void(id receiver, id<UISceneDelegate> delegate) {
                    LwsmfHookSceneDelegate(delegate);
                    IMP orig = LwsmfFindOriginalImpForClass(hookedCls, targetSel);
                    if (orig != nullptr) {
                        ((void (*)(id, SEL, id<UISceneDelegate>))orig)(receiver, targetSel, delegate);
                    }
                });
            },
            "v@:@");
    }
}

@end

@interface LwsmfDocumentPickerDelegate : NSObject <UIDocumentPickerDelegate, UIAdaptivePresentationControllerDelegate>
@property (nonatomic, assign) uint64_t generation;
@property (nonatomic, assign) BOOL isExport;
@property (nonatomic, assign) BOOL isModImport;
@end

@implementation LwsmfDocumentPickerDelegate

- (void)documentPicker:(UIDocumentPickerViewController *)controller
    didPickDocumentsAtURLs:(NSArray<NSURL *> *)urls {
    uint64_t gen = self.generation;
    if (self.isExport) {
        LwsmfFinishGeneration(gen, 0, urls.firstObject.path ?: @"");
        return;
    }

    // Detach the picker and mark import copy in-flight immediately so 60 Hz dismiss polling
    // cannot treat sheet dismissal as a user cancellation while the file is being transferred.
    @synchronized(LwsmfPickerLock()) {
        if (!sActive || sGeneration != gen) {
            return;
        }
        sImportCopyInFlight = YES;
        sDismissCheckPending = NO;
        sDetachedSinceUptime = 0.0;
        sActivePicker = nil;
        sActiveDelegate = nil;
        sPresentingRoot = nil;
    }

    BOOL isModMode = self.isModImport;
    NSURL *pickedUrl = urls.firstObject;
    if (pickedUrl == nil || !pickedUrl.isFileURL) {
        LwsmfFinishGeneration(gen, 2, @"", @"所选项目不是本地文件");
        return;
    }

    // Hold one security-scoped token across validation and transfer so iOS cannot reclaim
    // the temporary inbox copy before move/copy starts.
    BOOL scoped = [pickedUrl startAccessingSecurityScopedResource];
    BOOL transferredScopeToAsync = NO;
    @try {
        NSString *safeName = nil;
        NSString *valErr = nil;
        if (!LwsmfValidateImportUrl(pickedUrl, isModMode, &safeName, &valErr)) {
            LwsmfFinishGeneration(gen, 2, @"", valErr ?: @"文件校验未通过");
            return;
        }

        NSString *tmpRoot = LwsmfNormalizeVarPrefix(NSTemporaryDirectory());
        if (tmpRoot == nil || tmpRoot.length == 0) {
            LwsmfFinishGeneration(gen, 2, @"", @"无法访问系统临时目录");
            return;
        }
        NSString *tempDir = [tmpRoot
            stringByAppendingPathComponent:[NSString stringWithFormat:@"Lwsmf-import-%@", NSUUID.UUID.UUIDString]];
        NSFileManager *fm = [NSFileManager defaultManager];
        NSError *dirErr = nil;
        if (![fm createDirectoryAtPath:tempDir withIntermediateDirectories:YES attributes:nil error:&dirErr]) {
            LwsmfFinishGeneration(gen, 2, @"", @"创建导入临时目录失败");
            return;
        }
        NSString *canonicalTempDir = LwsmfCanonicalizePath(tempDir);
        if (canonicalTempDir == nil) {
            [fm removeItemAtPath:tempDir error:nil];
            LwsmfFinishGeneration(gen, 2, @"", @"解析导入临时目录路径失败");
            return;
        }

        NSString *destPath = [canonicalTempDir stringByAppendingPathComponent:safeName];

        transferredScopeToAsync = YES;
        dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{
            @autoreleasepool {
                @try {
                    BOOL activeForGen = NO;
                    @synchronized(LwsmfPickerLock()) {
                        activeForGen = (sActive && sGeneration == gen);
                    }
                    NSFileManager *bgFm = [[NSFileManager alloc] init];
                    if (!activeForGen) {
                        [bgFm removeItemAtPath:tempDir error:nil];
                        return;
                    }

                    NSString *canonicalStagingRoot = LwsmfCanonicalizePath(LwsmfStagingRootDir());
                    NSString *canonicalLibraryDir = LwsmfCanonicalLibraryDir();
                    NSString *canonicalDocumentsDir = LwsmfCanonicalDocumentsDir();
                    NSString *canonicalInboxDir = LwsmfDocumentsInboxDir();

                    NSFileCoordinator *coordinator = [[NSFileCoordinator alloc] initWithFilePresenter:nil];
                    __block NSError *coordErr = nil;
                    __block BOOL copied = NO;
                    __block NSString *copyFailReason = nil;
                    uint64_t copyMaxBytes = isModMode ? kLwsmfMaxModImportBytes : kLwsmfMaxImportBytes;
                    [coordinator coordinateReadingItemAtURL:pickedUrl
                                                  options:0
                                                    error:&coordErr
                                               byAccessor:^(NSURL *newURL) {
                        NSNumber *isDirNum = nil;
                        if ([newURL getResourceValue:&isDirNum forKey:NSURLIsDirectoryKey error:nil] && [isDirNum boolValue]) {
                            copyFailReason = @"不能直接选择文件夹";
                            return;
                        }
                        NSString *srcPath = newURL.path;
                        if (srcPath == nil || srcPath.length == 0) {
                            copyFailReason = @"无法读取所选文件路径";
                            return;
                        }
                        LwsmfStreamCopyResult copyRes;
                        copied = LwsmfStreamCopyLocalFile(
                            srcPath,
                            destPath,
                            canonicalTempDir,
                            safeName,
                            canonicalStagingRoot,
                            canonicalLibraryDir,
                            canonicalDocumentsDir,
                            canonicalInboxDir,
                            canonicalTempDir,
                            copyMaxBytes,
                            NO,
                            &copyRes,
                            isModMode);
                        if (!copied) {
                            copyFailReason = copyRes.failureReason;
                        }
                    }];

                    if (copied) {
                        NSString *destCanon = LwsmfCanonicalizePath(destPath);
                        if (destCanon != nil && LwsmfPathEqualsOrInsideDir(destCanon, canonicalTempDir)) {
                            if (!LwsmfFinishGenerationWithImportDir(gen, 0, destCanon, canonicalTempDir)) {
                                [bgFm removeItemAtPath:tempDir error:nil];
                            }
                        } else {
                            [bgFm removeItemAtPath:tempDir error:nil];
                            LwsmfFinishGeneration(gen, 2, @"", @"导入目标路径校验失败");
                        }
                    } else {
                        [bgFm removeItemAtPath:tempDir error:nil];
                        NSString *reason = copyFailReason ?: (coordErr.localizedDescription ?: @"读取所选文件失败");
                        LwsmfFinishGeneration(gen, 2, @"", reason);
                    }
                } @finally {
                    if (scoped) {
                        [pickedUrl stopAccessingSecurityScopedResource];
                    }
                }
            }
        });
    } @finally {
        if (scoped && !transferredScopeToAsync) {
            [pickedUrl stopAccessingSecurityScopedResource];
        }
    }
}

- (void)documentPickerWasCancelled:(UIDocumentPickerViewController *)controller {
    uint64_t gen = self.generation;
    @synchronized(LwsmfPickerLock()) {
        if (sActive && sGeneration == gen && sImportCopyInFlight) {
            return;
        }
    }
    LwsmfFinishGeneration(gen, 1, @"");
}

- (void)presentationControllerDidDismiss:(UIPresentationController *)presentationController {
    uint64_t gen = self.generation;
    @synchronized(LwsmfPickerLock()) {
        if (sActive && sGeneration == gen && sImportCopyInFlight) {
            return;
        }
    }
    LwsmfFinishGeneration(gen, 1, @"");
}

@end

extern "C" {

LWSMF_IOS_EXPORT void lwsmf_ios_handle_open_url(NSURL *url, BOOL isColdStart) {
    @autoreleasepool {
        if (url != nil) {
            LwsmfHandleOpenURLs(@[url], isColdStart);
        }
    }
}

LWSMF_IOS_EXPORT int lwsmf_ios_poll_pending_batch(char *out_buf, int buf_len) {
    @autoreleasepool {
        LwsmfScheduleStagingOrphanCleanupOnce();
        if (out_buf == nullptr || buf_len <= 0) {
            return 0;
        }
        out_buf[0] = '\0';

        @synchronized(LwsmfStagingLock()) {
            if (!LwsmfLoadPendingBatchesLocked()) {
                return 0;
            }
            if (sPendingBatches == nil || sPendingBatches.count == 0) {
                return 0;
            }

            // Keep snapshots stable for managed acknowledgement and within the bridge's 4 MiB buffer.
            NSData *jsonData = nil;
            while (sPendingBatches.count > 0) {
                NSDictionary *firstBatch = sPendingBatches.firstObject;
                NSError *err = nil;
                jsonData = [NSJSONSerialization dataWithJSONObject:firstBatch
                    options:NSJSONWritingWithoutEscapingSlashes | NSJSONWritingSortedKeys error:&err];
                if (jsonData != nil && err == nil && jsonData.length < 4U * 1024U * 1024U) {
                    break;
                }
                [sPendingBatches removeObjectAtIndex:0];
                if (!LwsmfSavePendingBatchesLocked()) {
                    [sPendingBatches insertObject:firstBatch atIndex:0];
                    return 0;
                }
                jsonData = nil;
            }
            if (jsonData == nil) {
                return 0;
            }

            size_t len = (size_t)jsonData.length;
            if (len + 1 > (size_t)buf_len) {
                if (len + 1 > (size_t)INT_MAX) {
                    return 0;
                }
                return -(int)(len + 1);
            }

            memcpy(out_buf, jsonData.bytes, len);
            out_buf[len] = '\0';
            return 1;
        }
    }
}

LWSMF_IOS_EXPORT int lwsmf_ios_ack_pending_batch(const char *batch_id) {
    @autoreleasepool {
        if (batch_id == nullptr || batch_id[0] == '\0') {
            return 0;
        }
        NSString *batchId = [NSString stringWithUTF8String:batch_id];
        if (!LwsmfIsSafeBatchId(batchId)) {
            return 0;
        }

        BOOL removed = NO;
        @synchronized(LwsmfStagingLock()) {
            if (!LwsmfLoadPendingBatchesLocked()) {
                return 0;
            }
            if (sPendingBatches != nil) {
                NSUInteger foundIndex = NSNotFound;
                NSDictionary *foundBatch = nil;
                for (NSUInteger i = 0; i < sPendingBatches.count; i++) {
                    id entryId = sPendingBatches[i][@"batch_id"];
                    if ([entryId isKindOfClass:[NSString class]] && [(NSString *)entryId isEqualToString:batchId]) {
                        foundIndex = i;
                        foundBatch = sPendingBatches[i];
                        break;
                    }
                }
                if (foundIndex != NSNotFound) {
                    [sPendingBatches removeObjectAtIndex:foundIndex];
                    if (LwsmfSavePendingBatchesLocked()) {
                        removed = YES;
                    } else {
                        [sPendingBatches insertObject:foundBatch atIndex:foundIndex];
                    }
                }
            }
        }

        if (!removed) {
            return 0;
        }

        NSString *stagingRoot = LwsmfStagingRootDir();
        if (stagingRoot != nil && stagingRoot.length > 0) {
            NSString *batchDir = [stagingRoot stringByAppendingPathComponent:batchId];
            NSFileManager *fm = [NSFileManager defaultManager];
            if ([fm fileExistsAtPath:batchDir]) {
                [fm removeItemAtPath:batchDir error:nil];
            }
        }

        return 1;
    }
}

static int LwsmfPresentImportPickerInternal(BOOL isModImport) {
    @autoreleasepool {
        LwsmfScheduleTempCleanupOnce();
        uint64_t gen = 0;
        @synchronized(LwsmfPickerLock()) {
            if (sActive) {
                return 0;
            }
            LwsmfCleanupStagingDirLocked();
            LwsmfCleanupPendingImportDirLocked();
            sActive = YES;
            sPresentationFinished = NO;
            sImportCopyInFlight = NO;
            sDismissCheckPending = NO;
            sDetachedSinceUptime = 0.0;
            sResultReady = NO;
            sResultStatus = 0;
            sResultPath = nil;
            sResultError = nil;
            sGeneration += 1;
            gen = sGeneration;
        }

        dispatch_async(dispatch_get_main_queue(), ^{
            @autoreleasepool {
                @synchronized(LwsmfPickerLock()) {
                    if (!sActive || sGeneration != gen) {
                        return;
                    }
                }

                UIViewController *topVC = LwsmfTopViewController();
                if (!LwsmfCanPresentFrom(topVC)) {
                    LwsmfFinishGeneration(gen, 2, @"", @"当前视图无法弹出文件选择器");
                    return;
                }

                NSArray<UTType *> *types = isModImport
                    ? @[UTTypeZIP, UTTypeData, UTTypeItem]
                    : @[UTTypeData, UTTypeItem, UTTypeJSON, UTTypeZIP];
                UIDocumentPickerViewController *picker = [[UIDocumentPickerViewController alloc]
                    initForOpeningContentTypes:types
                                        asCopy:YES];
                if (picker == nil) {
                    LwsmfFinishGeneration(gen, 2, @"", @"初始化系统文件选择器失败");
                    return;
                }
                picker.allowsMultipleSelection = NO;

                LwsmfDocumentPickerDelegate *delegate = [[LwsmfDocumentPickerDelegate alloc] init];
                delegate.generation = gen;
                delegate.isExport = NO;
                delegate.isModImport = isModImport;
                picker.delegate = delegate;
                picker.presentationController.delegate = delegate;

                @synchronized(LwsmfPickerLock()) {
                    if (!sActive || sGeneration != gen) {
                        return;
                    }
                    sActiveDelegate = delegate;
                    sActivePicker = picker;
                    sPresentingRoot = topVC;
                }

                [topVC presentViewController:picker
                                    animated:YES
                                  completion:^{
                                      @synchronized(LwsmfPickerLock()) {
                                          if (sActive && sGeneration == gen) {
                                              sPresentationFinished = YES;
                                          }
                                      }
                                  }];
                LwsmfSchedulePresentWatchdog(gen, picker);
            }
        });
        return 1;
    }
}

LWSMF_IOS_EXPORT int lwsmf_ios_present_import_picker(void) {
    return LwsmfPresentImportPickerInternal(NO);
}

LWSMF_IOS_EXPORT int lwsmf_ios_present_mod_import_picker(void) {
    return LwsmfPresentImportPickerInternal(YES);
}

LWSMF_IOS_EXPORT int lwsmf_ios_get_last_picker_error(char *out_buf, int buf_len) {
    @autoreleasepool {
        if (out_buf == nullptr || buf_len <= 0) {
            return 0;
        }
        out_buf[0] = '\0';
        @synchronized(LwsmfPickerLock()) {
            NSString *err = sResultError ?: @"";
            if (err.length == 0) {
                return 0;
            }
            NSUInteger maxBytes = (NSUInteger)(buf_len - 1);
            NSString *safeErr = LwsmfTruncateUtf8Scalars(err, maxBytes);
            const char *utf8 = safeErr.UTF8String ?: "";
            size_t len = strlen(utf8);
            size_t copyLen = (len <= maxBytes) ? len : maxBytes;
            // Never split a multi-byte UTF-8 sequence when clamping to buf_len - 1.
            while (copyLen > 0 && copyLen < len && (static_cast<unsigned char>(utf8[copyLen]) & 0xC0u) == 0x80u) {
                copyLen--;
            }
            memcpy(out_buf, utf8, copyLen);
            out_buf[copyLen] = '\0';
            sResultError = nil;
            return 1;
        }
    }
}

LWSMF_IOS_EXPORT int lwsmf_ios_present_export_picker(const char *source_path, const char *suggested_name) {
    @autoreleasepool {
        LwsmfScheduleTempCleanupOnce();
        if (source_path == nullptr || source_path[0] == '\0') {
            return 0;
        }
        // Copy C strings before dispatching asynchronously so caller buffers may be freed immediately.
        NSString *sourcePath = [NSString stringWithUTF8String:source_path];
        if (sourcePath == nil || sourcePath.length == 0) {
            return 0;
        }
        NSString *suggestedName = (suggested_name != nullptr && suggested_name[0] != '\0')
            ? [NSString stringWithUTF8String:suggested_name]
            : nil;

        uint64_t gen = 0;
        @synchronized(LwsmfPickerLock()) {
            if (sActive) {
                return 0;
            }
            LwsmfCleanupStagingDirLocked();
            LwsmfCleanupPendingImportDirLocked();
            sActive = YES;
            sPresentationFinished = NO;
            sImportCopyInFlight = NO;
            sDismissCheckPending = NO;
            sDetachedSinceUptime = 0.0;
            sResultReady = NO;
            sResultStatus = 0;
            sResultPath = nil;
            sResultError = nil;
            sGeneration += 1;
            gen = sGeneration;
        }

        dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{
            @autoreleasepool {
                @synchronized(LwsmfPickerLock()) {
                    if (!sActive || sGeneration != gen) {
                        return;
                    }
                }

                NSFileManager *fm = [[NSFileManager alloc] init];
                NSString *canonicalSourcePath = LwsmfCanonicalizePath(sourcePath);
                BOOL isDir = NO;
                if (canonicalSourcePath == nil
                    || !LwsmfIsAllowedExportSourcePath(canonicalSourcePath)
                    || ![fm fileExistsAtPath:canonicalSourcePath isDirectory:&isDir]
                    || isDir) {
                    LwsmfFinishGeneration(gen, 2, @"", @"导出源文件不可用或不被允许");
                    return;
                }

                NSString *tmpRoot = LwsmfNormalizeVarPrefix(NSTemporaryDirectory());
                if (tmpRoot == nil || tmpRoot.length == 0) {
                    LwsmfFinishGeneration(gen, 2, @"", @"无法访问系统临时目录");
                    return;
                }

                struct stat srcStat {};
                if (lstat(canonicalSourcePath.fileSystemRepresentation, &srcStat) != 0
                    || !S_ISREG(srcStat.st_mode)
                    || srcStat.st_size <= 0
                    || (uint64_t)srcStat.st_size > kLwsmfMaxExportBytes) {
                    LwsmfFinishGeneration(gen, 2, @"", @"导出源文件不可用或超过大小上限");
                    return;
                }
                if (!LwsmfCheckAvailableDiskSpace(tmpRoot, (uint64_t)srcStat.st_size, NO)) {
                    LwsmfFinishGeneration(gen, 2, @"", @"可用存储空间不足（需 >= 2.5 倍文件大小）");
                    return;
                }

                NSString *stagingDir = LwsmfNormalizeVarPrefix([tmpRoot
                    stringByAppendingPathComponent:[NSString stringWithFormat:@"Lwsmf-export-src-%@", NSUUID.UUID.UUIDString]]);
                NSError *err = nil;
                if (![fm createDirectoryAtPath:stagingDir withIntermediateDirectories:YES attributes:nil error:&err]) {
                    LwsmfFinishGeneration(gen, 2, @"", @"创建导出暂存目录失败");
                    return;
                }
                NSString *canonicalStagingDir = LwsmfCanonicalizePath(stagingDir);
                if (canonicalStagingDir == nil) {
                    [fm removeItemAtPath:stagingDir error:nil];
                    LwsmfFinishGeneration(gen, 2, @"", @"解析导出暂存目录路径失败");
                    return;
                }

                NSString *safeName = LwsmfSanitizeFilename(suggestedName ?: canonicalSourcePath.lastPathComponent, @"export.dat");
                NSString *stagedPath = [canonicalStagingDir stringByAppendingPathComponent:safeName];
                NSString *copyErr = nil;
                if (!LwsmfCopyExportFileNoFollow(canonicalSourcePath, stagedPath, kLwsmfMaxExportBytes, &copyErr)) {
                    [fm removeItemAtPath:canonicalStagingDir error:nil];
                    LwsmfFinishGeneration(gen, 2, @"", copyErr ?: @"复制导出文件失败");
                    return;
                }

                BOOL stillActive = NO;
                @synchronized(LwsmfPickerLock()) {
                    stillActive = (sActive && sGeneration == gen);
                    if (stillActive) {
                        LwsmfCleanupStagingDirLocked();
                        sExportStagingDir = canonicalStagingDir;
                    }
                }
                if (!stillActive) {
                    [fm removeItemAtPath:canonicalStagingDir error:nil];
                    return;
                }

                dispatch_async(dispatch_get_main_queue(), ^{
                    @autoreleasepool {
                        @synchronized(LwsmfPickerLock()) {
                            if (!sActive || sGeneration != gen) {
                                return;
                            }
                        }

                        UIViewController *topVC = LwsmfTopViewController();
                        if (!LwsmfCanPresentFrom(topVC)) {
                            LwsmfFinishGeneration(gen, 2, @"", @"当前视图无法弹出文件选择器");
                            return;
                        }

                        UIDocumentPickerViewController *picker = [[UIDocumentPickerViewController alloc]
                            initForExportingURLs:@[[NSURL fileURLWithPath:stagedPath]]
                                          asCopy:YES];
                        if (picker == nil) {
                            LwsmfFinishGeneration(gen, 2, @"", @"初始化系统文件选择器失败");
                            return;
                        }

                        LwsmfDocumentPickerDelegate *delegate = [[LwsmfDocumentPickerDelegate alloc] init];
                        delegate.generation = gen;
                        delegate.isExport = YES;
                        picker.delegate = delegate;
                        picker.presentationController.delegate = delegate;

                        @synchronized(LwsmfPickerLock()) {
                            if (!sActive || sGeneration != gen) {
                                return;
                            }
                            sActiveDelegate = delegate;
                            sActivePicker = picker;
                            sPresentingRoot = topVC;
                        }

                        [topVC presentViewController:picker
                                            animated:YES
                                          completion:^{
                                              @synchronized(LwsmfPickerLock()) {
                                                  if (sActive && sGeneration == gen) {
                                                      sPresentationFinished = YES;
                                                  }
                                              }
                                          }];
                        LwsmfSchedulePresentWatchdog(gen, picker);
                    }
                });
            }
        });
        return 1;
    }
}

LWSMF_IOS_EXPORT int lwsmf_ios_poll_picker_result(char *out_buf, int buf_len, int *out_status) {
    @autoreleasepool {
        if (out_buf == nullptr || buf_len <= 0) {
            if (out_status != nullptr) {
                *out_status = 2;
            }
            return 0;
        }

        @synchronized(LwsmfPickerLock()) {
            if (sResultReady) {
                int status = sResultStatus;
                NSString *path = sResultPath ?: @"";
                const char *utf8 = path.UTF8String ?: "";
                size_t len = strlen(utf8);
                if (len + 1 > (size_t)buf_len) {
                    out_buf[0] = '\0';
                    if (len + 1 > (size_t)INT_MAX) {
                        if (out_status != nullptr) {
                            *out_status = 2;
                        }
                        sResultError = @"返回路径超过缓冲区上限";
                        sResultReady = NO;
                        sResultStatus = 0;
                        sResultPath = nil;
                        LwsmfCleanupPendingImportDirLocked();
                        return 1;
                    }
                    // Retain the pending result and staged directory so the caller can retry with a larger buffer.
                    if (out_status != nullptr) {
                        *out_status = status;
                    }
                    return -(int)(len + 1);
                }
                memcpy(out_buf, utf8, len + 1);
                // Transfer ownership of the import temp directory to the caller once delivered.
                sPendingImportDir = nil;
                if (out_status != nullptr) {
                    *out_status = status;
                }
                sResultReady = NO;
                sResultStatus = 0;
                sResultPath = nil;
                return 1;
            }

            if (sActive && sPresentationFinished && !sImportCopyInFlight && !sDismissCheckPending && sActivePicker != nil) {
                sDismissCheckPending = YES;
                uint64_t gen = sGeneration;
                UIDocumentPickerViewController *picker = sActivePicker;
                UIViewController *root = sPresentingRoot;
                // Probe asynchronously to avoid deadlocking the Godot/main loop with dispatch_sync.
                dispatch_async(dispatch_get_main_queue(), ^{
                    @autoreleasepool {
                        BOOL notTransitioning = !picker.isBeingDismissed && !picker.isBeingPresented;
                        BOOL detached = notTransitioning && (
                            (picker.presentingViewController == nil &&
                             (!picker.viewIfLoaded || picker.viewIfLoaded.window == nil)) ||
                            (root != nil && root.presentedViewController != picker &&
                             picker.presentingViewController == nil));
                        BOOL shouldFinish = NO;
                        // Debounce detached state with monotonic uptime so slow remote XPC picker
                        // callbacks are not misclassified as user cancellation.
                        NSTimeInterval nowUptime = [[NSProcessInfo processInfo] systemUptime];
                        @synchronized(LwsmfPickerLock()) {
                            if (sActive && sGeneration == gen && !sImportCopyInFlight && sActivePicker == picker) {
                                sDismissCheckPending = NO;
                                if (detached) {
                                    if (sDetachedSinceUptime <= 0.0) {
                                        sDetachedSinceUptime = nowUptime;
                                    } else if ((nowUptime - sDetachedSinceUptime) >= kLwsmfDetachedDebounceSeconds) {
                                        shouldFinish = YES;
                                    }
                                } else {
                                    sDetachedSinceUptime = 0.0;
                                }
                            }
                        }
                        if (shouldFinish) {
                            LwsmfFinishGeneration(gen, 1, @"");
                        }
                    }
                });
            }
            return 0;
        }
    }
}

static id LwsmfNetLock() {
    static NSObject *lockObj = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        lockObj = [[NSObject alloc] init];
    });
    return lockObj;
}

static dispatch_queue_t LwsmfNetMonitorQueue() {
    static dispatch_queue_t queue = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        queue = dispatch_queue_create("com.lwsmf.remake.ios.nw_monitor", DISPATCH_QUEUE_SERIAL);
    });
    return queue;
}

static BOOL LwsmfIsExcludedNetworkInterface(NSString *ifName) {
    if (ifName == nil || ifName.length == 0) {
        return YES;
    }
    static NSArray<NSString *> *kExcludedPrefixes = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        kExcludedPrefixes = @[@"lo", @"pdp_ip", @"utun", @"ipsec", @"ppp", @"awdl", @"llw", @"anpi", @"ap"];
    });
    for (NSString *prefix in kExcludedPrefixes) {
        if ([ifName hasPrefix:prefix]) {
            return YES;
        }
    }
    return NO;
}

static BOOL LwsmfIsUsableLanIpv4(uint32_t hostAddr) {
    uint8_t b0 = (uint8_t)((hostAddr >> 24) & 0xFFu);
    uint8_t b1 = (uint8_t)((hostAddr >> 16) & 0xFFu);
    if (hostAddr == 0 || b0 == 127 || b0 >= 224) {
        return NO;
    }
    if (b0 == 169 && b1 == 254) {
        return NO;
    }
    // Exclude RFC 6598 CGNAT (100.64.0.0/10) carrier and VPN tunnel addresses.
    if ((hostAddr & 0xFFC00000u) == 0x64400000u) {
        return NO;
    }
    return YES;
}

static void LwsmfSnapshotPathInterfaces(NSSet<NSString *> **outWifi, NSSet<NSString *> **outWired) {
    static nw_path_monitor_t sMonitor = nullptr;
    static NSMutableSet<NSString *> *sWifiIfs = nil;
    static NSMutableSet<NSString *> *sWiredIfs = nil;
    static dispatch_semaphore_t sInitialSem = nil;
    static BOOL sInitialReady = NO;
    static BOOL sInitialWaitConsumed = NO;
    static NSSet<NSString *> *sLastWifiIfs = nil;
    static NSSet<NSString *> *sLastWiredIfs = nil;
    static dispatch_once_t onceToken;

    dispatch_once(&onceToken, ^{
        sWifiIfs = [NSMutableSet set];
        sWiredIfs = [NSMutableSet set];
        sInitialSem = dispatch_semaphore_create(0);
        sMonitor = nw_path_monitor_create();
        if (sMonitor != nullptr) {
            nw_path_monitor_set_queue(sMonitor, LwsmfNetMonitorQueue());
            nw_path_monitor_set_update_handler(sMonitor, ^(nw_path_t path) {
                NSMutableSet<NSString *> *wifi = [NSMutableSet set];
                NSMutableSet<NSString *> *wired = [NSMutableSet set];
                if (path != nullptr) {
                    nw_path_enumerate_interfaces(path, ^bool(nw_interface_t iface) {
                        const char *cname = nw_interface_get_name(iface);
                        if (cname != nullptr && cname[0] != '\0') {
                            NSString *name = [NSString stringWithUTF8String:cname];
                            nw_interface_type_t itype = nw_interface_get_type(iface);
                            if (itype == nw_interface_type_wifi) {
                                [wifi addObject:name];
                            } else if (itype == nw_interface_type_wired) {
                                [wired addObject:name];
                            }
                        }
                        return true;
                    });
                }
                BOOL shouldSignal = NO;
                @synchronized(LwsmfNetLock()) {
                    sWifiIfs = wifi;
                    sWiredIfs = wired;
                    sLastWifiIfs = [wifi copy];
                    sLastWiredIfs = [wired copy];
                    if (!sInitialReady) {
                        sInitialReady = YES;
                        shouldSignal = YES;
                    }
                }
                if (shouldSignal) {
                    dispatch_semaphore_signal(sInitialSem);
                }
            });
            nw_path_monitor_start(sMonitor);
        } else {
            sInitialReady = YES;
        }
    });

    BOOL needWait = NO;
    @synchronized(LwsmfNetLock()) {
        if (!sInitialReady && !sInitialWaitConsumed) {
            sInitialWaitConsumed = YES;
            needWait = YES;
        }
    }
    if (needWait && sInitialSem != nil) {
        // Godot polls this from the main thread, so keep the wait short and fall back to the cached snapshot.
        dispatch_semaphore_wait(sInitialSem, dispatch_time(DISPATCH_TIME_NOW, (int64_t)(20 * NSEC_PER_MSEC)));
    }

    @synchronized(LwsmfNetLock()) {
        NSSet<NSString *> *wifi = [sWifiIfs copy] ?: [NSSet set];
        NSSet<NSString *> *wired = [sWiredIfs copy] ?: [NSSet set];
        // Fall back to cached snapshots only before the initial nw_path_monitor callback arrives;
        // once live snapshots arrive, an empty set indicates an explicit disconnect.
        if (!sInitialReady) {
            if (wifi.count == 0 && sLastWifiIfs != nil) {
                wifi = sLastWifiIfs;
            }
            if (wired.count == 0 && sLastWiredIfs != nil) {
                wired = sLastWiredIfs;
            }
        }
        if (outWifi != nullptr) {
            *outWifi = wifi;
        }
        if (outWired != nullptr) {
            *outWired = wired;
        }
    }
}

LWSMF_IOS_EXPORT int lwsmf_ios_trigger_local_network_privacy_alert(void) {
    @autoreleasepool {
        // Apple TN3179: connected UDP socket to link-local fe80::1%<ifIndex>:9 triggers the local
        // network permission prompt without emitting network packets or needing multicast entitlement.
        struct ifaddrs *ifap = nullptr;
        if (getifaddrs(&ifap) != 0 || ifap == nullptr) {
            return 0;
        }

        // Probe every qualifying interface without early break so secondary interfaces
        // (e.g. bridge100) listed earlier in getifaddrs() do not skip primary Wi-Fi (en0).
        BOOL anyConnected = NO;
        NSMutableSet<NSString *> *seen = [NSMutableSet set];
        for (struct ifaddrs *ifa = ifap; ifa != nullptr; ifa = ifa->ifa_next) {
            if (ifa->ifa_name == nullptr || ifa->ifa_name[0] == '\0') {
                continue;
            }
            unsigned int flags = ifa->ifa_flags;
            if ((flags & (IFF_UP | IFF_RUNNING | IFF_BROADCAST)) != (IFF_UP | IFF_RUNNING | IFF_BROADCAST)) {
                continue;
            }
            if ((flags & IFF_LOOPBACK) != 0) {
                continue;
            }
            NSString *ifName = [NSString stringWithUTF8String:ifa->ifa_name];
            if (ifName == nil || [seen containsObject:ifName] || LwsmfIsExcludedNetworkInterface(ifName)) {
                continue;
            }
            [seen addObject:ifName];

            unsigned int ifIndex = if_nametoindex(ifa->ifa_name);
            if (ifIndex == 0) {
                continue;
            }

            struct sockaddr_in6 addr {};
            addr.sin6_len = sizeof(addr);
            addr.sin6_family = AF_INET6;
            addr.sin6_port = htons(9);
            addr.sin6_scope_id = ifIndex;
            if (inet_pton(AF_INET6, "fe80::1", &addr.sin6_addr) != 1) {
                continue;
            }

            int sock = socket(AF_INET6, SOCK_DGRAM, 0);
            if (sock < 0) {
                continue;
            }
            int rc = connect(sock, reinterpret_cast<const struct sockaddr *>(&addr), sizeof(addr));
            close(sock);
            if (rc == 0) {
                anyConnected = YES;
            }
        }
        freeifaddrs(ifap);
        return anyConnected ? 1 : 0;
    }
}

LWSMF_IOS_EXPORT int lwsmf_ios_get_classified_lan_ips(char *out_buf, int buf_len) {
    @autoreleasepool {
        if (out_buf == nullptr || buf_len <= 0) {
            return 0;
        }
        out_buf[0] = '\0';

        NSSet<NSString *> *wifiIfs = nil;
        NSSet<NSString *> *wiredIfs = nil;
        LwsmfSnapshotPathInterfaces(&wifiIfs, &wiredIfs);

        struct ifaddrs *ifap = nullptr;
        if (getifaddrs(&ifap) != 0 || ifap == nullptr) {
            return 0;
        }

        NSString *wifiDirect = nil;
        NSString *wiredDirect = nil;
        NSString *enFallback = nil;
        NSString *hotspotIp = nil;

        for (struct ifaddrs *ifa = ifap; ifa != nullptr; ifa = ifa->ifa_next) {
            if (ifa->ifa_name == nullptr || ifa->ifa_addr == nullptr || ifa->ifa_addr->sa_family != AF_INET) {
                continue;
            }
            unsigned int flags = ifa->ifa_flags;
            if ((flags & IFF_UP) == 0 || (flags & IFF_LOOPBACK) != 0) {
                continue;
            }
            NSString *ifName = [NSString stringWithUTF8String:ifa->ifa_name];
            if (LwsmfIsExcludedNetworkInterface(ifName)) {
                continue;
            }

            const struct sockaddr_in *sin = reinterpret_cast<const struct sockaddr_in *>(ifa->ifa_addr);
            uint32_t hostAddr = ntohl(sin->sin_addr.s_addr);
            if (!LwsmfIsUsableLanIpv4(hostAddr)) {
                continue;
            }

            char ipStr[INET_ADDRSTRLEN] = {};
            if (inet_ntop(AF_INET, &sin->sin_addr, ipStr, sizeof(ipStr)) == nullptr) {
                continue;
            }
            NSString *ip = [NSString stringWithUTF8String:ipStr];
            if (ip == nil || ip.length == 0) {
                continue;
            }

            if ([wifiIfs containsObject:ifName]) {
                if (wifiDirect == nil) {
                    wifiDirect = ip;
                }
            } else if ([wiredIfs containsObject:ifName]) {
                if (wiredDirect == nil) {
                    wiredDirect = ip;
                }
            } else if ([ifName hasPrefix:@"bridge"]) {
                if (hotspotIp == nil) {
                    hotspotIp = ip;
                }
            } else if ([ifName hasPrefix:@"en"]) {
                if (enFallback == nil) {
                    enFallback = ip;
                }
            }
        }
        freeifaddrs(ifap);

        NSString *selectedWifi = wifiDirect ?: wiredDirect ?: enFallback ?: @"";
        NSString *selectedHotspot = hotspotIp ?: @"";

        NSDictionary *payload = @{
            @"wifi": selectedWifi,
            @"hotspot": selectedHotspot,
        };
        NSError *err = nil;
        NSData *jsonData = [NSJSONSerialization dataWithJSONObject:payload
                                                           options:NSJSONWritingWithoutEscapingSlashes
                                                             error:&err];
        if (jsonData == nil || err != nil) {
            return 0;
        }
        size_t len = (size_t)jsonData.length;
        if (len + 1 > (size_t)buf_len) {
            if (len + 1 > (size_t)INT_MAX) {
                return 0;
            }
            return -(int)(len + 1);
        }
        memcpy(out_buf, jsonData.bytes, len);
        out_buf[len] = '\0';
        return 1;
    }
}

LWSMF_IOS_EXPORT int lwsmf_ios_get_max_refresh_rate_hz(void) {
    @autoreleasepool {
        if ([NSThread isMainThread]) {
            LwsmfRefreshCachedMaxRefreshRateOnMain();
        } else {
            dispatch_async(dispatch_get_main_queue(), ^{
                @autoreleasepool {
                    LwsmfRefreshCachedMaxRefreshRateOnMain();
                }
            });
        }
        return sCachedMaxRefreshRateHz.load(std::memory_order_relaxed);
    }
}

}  // extern "C"
