#import <Foundation/Foundation.h>
#import <UIKit/UIKit.h>
#import <UniformTypeIdentifiers/UniformTypeIdentifiers.h>

#include <stdint.h>
#include <string.h>

#define LWSMF_IOS_EXPORT __attribute__((visibility("default"))) __attribute__((used))

@class LwsmfDocumentPickerDelegate;

namespace {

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
static BOOL sDismissCheckPending = NO;
static BOOL sResultReady = NO;
static int sResultStatus = 0;
static NSString *sResultPath = nil;
static uint64_t sGeneration = 0;
static LwsmfDocumentPickerDelegate *sActiveDelegate = nil;
static UIDocumentPickerViewController *sActivePicker = nil;
static __weak UIViewController *sPresentingRoot = nil;
static NSString *sExportStagingDir = nil;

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

static void LwsmfCleanupStagingDirLocked() {
    if (sExportStagingDir != nil) {
        [[NSFileManager defaultManager] removeItemAtPath:sExportStagingDir error:nil];
        sExportStagingDir = nil;
    }
}

static void LwsmfFinishGeneration(uint64_t generation, int status, NSString *path) {
    @synchronized(LwsmfPickerLock()) {
        if (!sActive || sGeneration != generation) {
            return;
        }
        LwsmfCleanupStagingDirLocked();
        sActive = NO;
        sPresentationFinished = NO;
        sDismissCheckPending = NO;
        sActiveDelegate = nil;
        sActivePicker = nil;
        sPresentingRoot = nil;
        sResultStatus = status;
        sResultPath = path ?: @"";
        sResultReady = YES;
    }
}

}  // namespace

@interface LwsmfDocumentPickerDelegate : NSObject <UIDocumentPickerDelegate, UIAdaptivePresentationControllerDelegate>
@property (nonatomic, assign) uint64_t generation;
@property (nonatomic, assign) BOOL isExport;
@end

@implementation LwsmfDocumentPickerDelegate

- (void)documentPicker:(UIDocumentPickerViewController *)controller
    didPickDocumentsAtURLs:(NSArray<NSURL *> *)urls {
    if (self.isExport) {
        LwsmfFinishGeneration(self.generation, 0, urls.firstObject.path ?: @"");
        return;
    }

    NSURL *pickedUrl = urls.firstObject;
    if (pickedUrl == nil) {
        LwsmfFinishGeneration(self.generation, 2, @"");
        return;
    }

    NSString *tempDir = [NSTemporaryDirectory()
        stringByAppendingPathComponent:[NSString stringWithFormat:@"Lwsmf-import-%@", NSUUID.UUID.UUIDString]];
    NSFileManager *fm = [NSFileManager defaultManager];
    NSError *dirErr = nil;
    if (![fm createDirectoryAtPath:tempDir withIntermediateDirectories:YES attributes:nil error:&dirErr]) {
        LwsmfFinishGeneration(self.generation, 2, @"");
        return;
    }

    NSString *safeName = LwsmfSanitizeFilename(pickedUrl.lastPathComponent, @"imported_file");
    NSString *destPath = [tempDir stringByAppendingPathComponent:safeName];
    NSURL *destUrl = [NSURL fileURLWithPath:destPath];

    // Opening with asCopy:YES may still provide either a security-scoped URL or an inbox copy.
    BOOL scoped = [pickedUrl startAccessingSecurityScopedResource];
    BOOL copied = NO;
    NSError *copyErr = nil;
    @try {
        copied = [fm copyItemAtURL:pickedUrl toURL:destUrl error:&copyErr];
    } @finally {
        if (scoped) {
            [pickedUrl stopAccessingSecurityScopedResource];
        }
    }

    if (copied) {
        LwsmfFinishGeneration(self.generation, 0, destPath);
    } else {
        [fm removeItemAtPath:tempDir error:nil];
        LwsmfFinishGeneration(self.generation, 2, @"");
    }
}

- (void)documentPickerWasCancelled:(UIDocumentPickerViewController *)controller {
    LwsmfFinishGeneration(self.generation, 1, @"");
}

- (void)presentationControllerDidDismiss:(UIPresentationController *)presentationController {
    LwsmfFinishGeneration(self.generation, 1, @"");
}

@end

extern "C" {

LWSMF_IOS_EXPORT int lwsmf_ios_present_import_picker(void) {
    uint64_t gen = 0;
    @synchronized(LwsmfPickerLock()) {
        if (sActive) {
            return 0;
        }
        sActive = YES;
        sPresentationFinished = NO;
        sDismissCheckPending = NO;
        sResultReady = NO;
        sResultStatus = 0;
        sResultPath = nil;
        sGeneration += 1;
        gen = sGeneration;
    }

    dispatch_async(dispatch_get_main_queue(), ^{
        @synchronized(LwsmfPickerLock()) {
            if (!sActive || sGeneration != gen) {
                return;
            }
        }

        UIViewController *topVC = LwsmfTopViewController();
        if (topVC == nil) {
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
    });
    return 1;
}

LWSMF_IOS_EXPORT int lwsmf_ios_present_export_picker(const char *source_path, const char *suggested_name) {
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
        sActive = YES;
        sPresentationFinished = NO;
        sDismissCheckPending = NO;
        sResultReady = NO;
        sResultStatus = 0;
        sResultPath = nil;
        sGeneration += 1;
        gen = sGeneration;
    }

    dispatch_async(dispatch_get_main_queue(), ^{
        @synchronized(LwsmfPickerLock()) {
            if (!sActive || sGeneration != gen) {
                return;
            }
        }

        NSFileManager *fm = [NSFileManager defaultManager];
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

        UIViewController *topVC = LwsmfTopViewController();
        if (topVC == nil) {
            [fm removeItemAtPath:stagingDir error:nil];
            LwsmfFinishGeneration(gen, 2, @"");
            return;
        }

        UIDocumentPickerViewController *picker = [[UIDocumentPickerViewController alloc]
            initForExportingURLs:@[[NSURL fileURLWithPath:stagedPath]]
                          asCopy:YES];
        if (picker == nil) {
            [fm removeItemAtPath:stagingDir error:nil];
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
                [fm removeItemAtPath:stagingDir error:nil];
                return;
            }
            sExportStagingDir = stagingDir;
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
    });
    return 1;
}

LWSMF_IOS_EXPORT int lwsmf_ios_poll_picker_result(char *out_buf, int buf_len, int *out_status) {
    @synchronized(LwsmfPickerLock()) {
        if (sResultReady) {
            int status = sResultStatus;
            NSString *path = sResultPath ?: @"";
            if (out_buf != nullptr && buf_len > 0) {
                const char *utf8 = path.UTF8String ?: "";
                size_t len = strlen(utf8);
                if (len < (size_t)buf_len) {
                    memcpy(out_buf, utf8, len + 1);
                } else {
                    out_buf[0] = '\0';
                    status = 2;
                }
            }
            if (out_status != nullptr) {
                *out_status = status;
            }
            sResultReady = NO;
            sResultStatus = 0;
            sResultPath = nil;
            return 1;
        }

        if (sActive && sPresentationFinished && !sDismissCheckPending && sActivePicker != nil) {
            sDismissCheckPending = YES;
            uint64_t gen = sGeneration;
            UIDocumentPickerViewController *picker = sActivePicker;
            UIViewController *root = sPresentingRoot;
            // Probe asynchronously to avoid deadlocking the Godot/main loop with dispatch_sync.
            dispatch_async(dispatch_get_main_queue(), ^{
                BOOL detached = (picker.presentingViewController == nil &&
                                 (!picker.viewIfLoaded || picker.viewIfLoaded.window == nil)) ||
                                (root != nil && root.presentedViewController != picker &&
                                 picker.presentingViewController == nil);
                if (detached) {
                    LwsmfFinishGeneration(gen, 1, @"");
                } else {
                    @synchronized(LwsmfPickerLock()) {
                        if (sGeneration == gen) {
                            sDismissCheckPending = NO;
                        }
                    }
                }
            });
        }
        return 0;
    }
}

}  // extern "C"
