#import <Foundation/Foundation.h>
#import <UIKit/UIKit.h>
#import <UniformTypeIdentifiers/UniformTypeIdentifiers.h>

#include <stdint.h>
#include <string.h>

#define LWSMF_IOS_EXPORT __attribute__((visibility("default"))) __attribute__((used))

@class LwsmfDocumentPickerDelegate;

namespace {

static constexpr uint64_t kLwsmfMaxImportBytes = 256ULL * 1024ULL * 1024ULL;
static constexpr NSTimeInterval kLwsmfPresentWatchdogSeconds = 1.2;
static constexpr NSTimeInterval kLwsmfDetachedDebounceSeconds = 0.45;
static constexpr NSTimeInterval kLwsmfExpiredTempSeconds = 300.0;

static id LwsmfPickerLock() {
    static NSObject *lockObj = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        lockObj = [[NSObject alloc] init];
    });
    return lockObj;
}

static BOOL sActive = NO;
static BOOL sPresentationFinished = NO;
static BOOL sImportCopyInFlight = NO;
static BOOL sDismissCheckPending = NO;
static NSTimeInterval sDetachedSinceUptime = 0.0;
static BOOL sResultReady = NO;
static int sResultStatus = 0;
static NSString *sResultPath = nil;
static uint64_t sGeneration = 0;
static LwsmfDocumentPickerDelegate *sActiveDelegate = nil;
static UIDocumentPickerViewController *sActivePicker = nil;
static __weak UIViewController *sPresentingRoot = nil;
static NSString *sExportStagingDir = nil;
static NSString *sPendingImportDir = nil;

static NSString *LwsmfSanitizeFilename(NSString *rawName, NSString *fallback) {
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
    for (NSUInteger i = 0; i < leaf.length; i++) {
        unichar ch = [leaf characterAtIndex:i];
        if ([controlChars characterIsMember:ch]) {
            continue;
        }
        if (ch == '/' || ch == '\\' || ch == ':') {
            [cleaned appendString:@"_"];
        } else {
            [cleaned appendFormat:@"%C", ch];
        }
    }
    NSString *trimmed = [cleaned stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]];
    if (trimmed.length == 0 || [trimmed isEqualToString:@"."] || [trimmed isEqualToString:@".."]) {
        return fallback;
    }
    return trimmed;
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

static BOOL LwsmfFinishGenerationWithImportDir(uint64_t generation, int status, NSString *path, NSString *importDir) {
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
        sResultReady = YES;
        return YES;
    }
}

static void LwsmfFinishGeneration(uint64_t generation, int status, NSString *path) {
    LwsmfFinishGenerationWithImportDir(generation, status, path, nil);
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
                    LwsmfFinishGeneration(gen, 2, @"");
                }
            }
        });
}

// Caller holds any required security-scoped access for pickedUrl.
static BOOL LwsmfValidateImportUrl(NSURL *pickedUrl, NSString **outName) {
    if (pickedUrl == nil || !pickedUrl.isFileURL) {
        return NO;
    }
    NSNumber *isDirNum = nil;
    if ([pickedUrl getResourceValue:&isDirNum forKey:NSURLIsDirectoryKey error:nil] && [isDirNum boolValue]) {
        return NO;
    }
    NSFileManager *fm = [NSFileManager defaultManager];
    NSString *path = pickedUrl.path;
    BOOL isDir = NO;
    if (path != nil && [fm fileExistsAtPath:path isDirectory:&isDir] && isDir) {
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
            return NO;
        }
        fileSize = [attrSize unsignedLongLongValue];
    } else {
        return NO;
    }
    if (fileSize > kLwsmfMaxImportBytes) {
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
                NSString *tmpRoot = NSTemporaryDirectory();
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
                    NSString *fullPath = [tmpRoot stringByAppendingPathComponent:name];
                    @synchronized(LwsmfPickerLock()) {
                        if ([fullPath isEqualToString:sPendingImportDir] || [fullPath isEqualToString:sExportStagingDir]) {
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

@interface LwsmfDocumentPickerDelegate : NSObject <UIDocumentPickerDelegate, UIAdaptivePresentationControllerDelegate>
@property (nonatomic, assign) uint64_t generation;
@property (nonatomic, assign) BOOL isExport;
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

    NSURL *pickedUrl = urls.firstObject;
    if (pickedUrl == nil || !pickedUrl.isFileURL) {
        LwsmfFinishGeneration(gen, 2, @"");
        return;
    }

    // Hold one security-scoped token across validation and transfer so iOS cannot reclaim
    // the temporary inbox copy before move/copy starts.
    BOOL scoped = [pickedUrl startAccessingSecurityScopedResource];
    BOOL transferredScopeToAsync = NO;
    @try {
        NSString *safeName = nil;
        if (!LwsmfValidateImportUrl(pickedUrl, &safeName)) {
            LwsmfFinishGeneration(gen, 2, @"");
            return;
        }

        NSString *tempDir = [NSTemporaryDirectory()
            stringByAppendingPathComponent:[NSString stringWithFormat:@"Lwsmf-import-%@", NSUUID.UUID.UUIDString]];
        NSFileManager *fm = [NSFileManager defaultManager];
        NSError *dirErr = nil;
        if (![fm createDirectoryAtPath:tempDir withIntermediateDirectories:YES attributes:nil error:&dirErr]) {
            LwsmfFinishGeneration(gen, 2, @"");
            return;
        }

        NSString *destPath = [tempDir stringByAppendingPathComponent:safeName];
        NSURL *destUrl = [NSURL fileURLWithPath:destPath];
        NSURL *tempDirUrl = [NSURL fileURLWithPath:tempDir isDirectory:YES];

        // Guard moveItemAtURL with a same-volume check so it stays an instant rename and never
        // falls back to a synchronous cross-volume copy on the main thread.
        id srcVol = nil;
        id dstVol = nil;
        BOOL sameVolume = [pickedUrl getResourceValue:&srcVol forKey:NSURLVolumeIdentifierKey error:nil]
            && [tempDirUrl getResourceValue:&dstVol forKey:NSURLVolumeIdentifierKey error:nil]
            && srcVol != nil && [srcVol isEqual:dstVol];
        NSError *moveErr = nil;
        if (sameVolume && [fm moveItemAtURL:pickedUrl toURL:destUrl error:&moveErr]) {
            if (!LwsmfFinishGenerationWithImportDir(gen, 0, destPath, tempDir)) {
                [fm removeItemAtPath:tempDir error:nil];
            }
            return;
        }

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

                    NSError *copyErr = nil;
                    BOOL copied = [bgFm copyItemAtURL:pickedUrl toURL:destUrl error:&copyErr];
                    if (copied) {
                        if (!LwsmfFinishGenerationWithImportDir(gen, 0, destPath, tempDir)) {
                            [bgFm removeItemAtPath:tempDir error:nil];
                        }
                    } else {
                        [bgFm removeItemAtPath:tempDir error:nil];
                        LwsmfFinishGeneration(gen, 2, @"");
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

LWSMF_IOS_EXPORT int lwsmf_ios_present_import_picker(void) {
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
                    LwsmfFinishGeneration(gen, 2, @"");
                    return;
                }

                UIDocumentPickerViewController *picker = [[UIDocumentPickerViewController alloc]
                    initForOpeningContentTypes:@[UTTypeData, UTTypeItem, UTTypeJSON, UTTypeZIP]
                                        asCopy:YES];
                if (picker == nil) {
                    LwsmfFinishGeneration(gen, 2, @"");
                    return;
                }
                picker.allowsMultipleSelection = NO;

                LwsmfDocumentPickerDelegate *delegate = [[LwsmfDocumentPickerDelegate alloc] init];
                delegate.generation = gen;
                delegate.isExport = NO;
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
                BOOL isDir = NO;
                if (![fm fileExistsAtPath:sourcePath isDirectory:&isDir] || isDir) {
                    LwsmfFinishGeneration(gen, 2, @"");
                    return;
                }

                NSString *stagingDir = [NSTemporaryDirectory()
                    stringByAppendingPathComponent:[NSString stringWithFormat:@"Lwsmf-export-src-%@", NSUUID.UUID.UUIDString]];
                NSError *err = nil;
                if (![fm createDirectoryAtPath:stagingDir withIntermediateDirectories:YES attributes:nil error:&err]) {
                    LwsmfFinishGeneration(gen, 2, @"");
                    return;
                }

                NSString *safeName = LwsmfSanitizeFilename(suggestedName ?: sourcePath.lastPathComponent, @"export.dat");
                NSString *stagedPath = [stagingDir stringByAppendingPathComponent:safeName];
                if (![fm copyItemAtPath:sourcePath toPath:stagedPath error:&err]) {
                    [fm removeItemAtPath:stagingDir error:nil];
                    LwsmfFinishGeneration(gen, 2, @"");
                    return;
                }

                BOOL stillActive = NO;
                @synchronized(LwsmfPickerLock()) {
                    stillActive = (sActive && sGeneration == gen);
                    if (stillActive) {
                        LwsmfCleanupStagingDirLocked();
                        sExportStagingDir = stagingDir;
                    }
                }
                if (!stillActive) {
                    [fm removeItemAtPath:stagingDir error:nil];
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
                            LwsmfFinishGeneration(gen, 2, @"");
                            return;
                        }

                        UIDocumentPickerViewController *picker = [[UIDocumentPickerViewController alloc]
                            initForExportingURLs:@[[NSURL fileURLWithPath:stagedPath]]
                                          asCopy:YES];
                        if (picker == nil) {
                            LwsmfFinishGeneration(gen, 2, @"");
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
                if (len < (size_t)buf_len) {
                    memcpy(out_buf, utf8, len + 1);
                    // Transfer ownership of the import temp directory to the caller once delivered.
                    sPendingImportDir = nil;
                } else {
                    out_buf[0] = '\0';
                    status = 2;
                    LwsmfCleanupPendingImportDirLocked();
                }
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

}  // extern "C"
