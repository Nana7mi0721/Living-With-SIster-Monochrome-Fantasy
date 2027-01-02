#import "LwsmfIosHost.h"
#import <AVFoundation/AVFoundation.h>
#import <UniformTypeIdentifiers/UniformTypeIdentifiers.h>
#include <arpa/inet.h>
#include <fcntl.h>
#include <ifaddrs.h>
#include <net/if.h>
#include <sys/stat.h>
#include <unistd.h>

void lwsmf_ios_refresh_lan(void) {
    uint32_t address = 0;
    struct ifaddrs *list = NULL;
    if (getifaddrs(&list) == 0) {
        for (struct ifaddrs *item = list; item; item = item->ifa_next) {
            if (!item->ifa_addr || item->ifa_addr->sa_family != AF_INET || strcmp(item->ifa_name, "en0")) continue;
            if (!(item->ifa_flags & IFF_UP) || (item->ifa_flags & IFF_LOOPBACK)) continue;
            const struct sockaddr_in *sin = (const struct sockaddr_in *)item->ifa_addr;
            uint32_t host = ntohl(sin->sin_addr.s_addr);
            if ((host >> 24) == 10 || (host >> 20) == 0xac1 || (host >> 16) == 0xc0a8) {
                address = host;
                break;
            }
        }
        freeifaddrs(list);
    }
    lwsmf_shell_set_lan_ipv4_hint(address);
}

static const off_t archiveLimit = 256 * 1024 * 1024;

static BOOL stageSave(NSURL *source, NSURL *target) {
    if (!source.isFileURL) return NO;
    int input = open(source.fileSystemRepresentation, O_RDONLY | O_NOFOLLOW | O_NONBLOCK);
    if (input < 0) return NO;
    struct stat info;
    unsigned char buffer[65536];
    BOOL valid = fstat(input, &info) == 0 && S_ISREG(info.st_mode) && info.st_size >= 4 &&
        info.st_size <= archiveLimit && pread(input, buffer, 4, 0) == 4;
    if (valid && memcmp(buffer, "PK\003\004", 4) != 0) valid = info.st_size <= 32 * 1024 * 1024;
    int output = valid ? open(target.fileSystemRepresentation, O_WRONLY | O_CREAT | O_EXCL, 0600) : -1;
    off_t total = 0;
    while (output >= 0 && total < info.st_size) {
        ssize_t count = read(input, buffer, sizeof(buffer));
        if (count <= 0 || total + count > info.st_size || write(output, buffer, count) != count) break;
        total += count;
    }
    close(input);
    return output >= 0 && close(output) == 0 && total == info.st_size;
}

@interface LwsmfIosHost : UIView <UIDocumentPickerDelegate>
@property(nonatomic, weak) UIViewController *controller;
@property(nonatomic, strong) NSURL *transfer;
@property(nonatomic) BOOL exporting;
@property(nonatomic) BOOL interrupted;
@end

static __weak LwsmfIosHost *current;

@implementation LwsmfIosHost
- (void)safeAreaInsetsDidChange {
    [super safeAreaInsetsDidChange];
    UIEdgeInsets safe = self.safeAreaInsets;
    CGFloat scale = self.window.screen.scale;
    lwsmf_shell_set_insets(ceil(safe.left * scale), ceil(safe.top * scale),
                           ceil(safe.right * scale), ceil(safe.bottom * scale));
}

- (void)hostEvent:(NSNotification *)event {
    dispatch_async(dispatch_get_main_queue(), ^{
        if (current != self) return;
        if ([event.name isEqual:UIApplicationDidReceiveMemoryWarningNotification]) {
            lwsmf_shell_on_lifecycle(2);
            return;
        }
        if ([event.name isEqual:UIApplicationWillResignActiveNotification]) {
            lwsmf_shell_on_audio_focus(false);
            lwsmf_shell_on_lifecycle(0);
            return;
        }
        if ([event.name isEqual:UIApplicationDidBecomeActiveNotification]) {
            lwsmf_shell_on_lifecycle(1);
            lwsmf_ios_refresh_lan();
        }
        if ([event.name isEqual:AVAudioSessionInterruptionNotification]) {
            self.interrupted = [event.userInfo[AVAudioSessionInterruptionTypeKey] unsignedIntegerValue]
                == AVAudioSessionInterruptionTypeBegan;
            NSUInteger options = [event.userInfo[AVAudioSessionInterruptionOptionKey] unsignedIntegerValue];
            if (self.interrupted || !(options & AVAudioSessionInterruptionOptionShouldResume)) {
                lwsmf_shell_on_audio_focus(false);
                return;
            }
        }
        NSUInteger reason = [event.userInfo[AVAudioSessionRouteChangeReasonKey] unsignedIntegerValue];
        BOOL allowed = !self.interrupted && reason != AVAudioSessionRouteChangeReasonOldDeviceUnavailable &&
            UIApplication.sharedApplication.applicationState == UIApplicationStateActive;
        BOOL active = allowed && [AVAudioSession.sharedInstance setActive:YES error:nil];
        lwsmf_shell_on_audio_focus(active);
    });
}

- (void)finishTransfer:(BOOL)success {
    if (self.transfer) [NSFileManager.defaultManager removeItemAtURL:self.transfer error:nil];
    self.transfer = nil;
    if (!success && self.controller.view.window) {
        UIAlertController *alert = [UIAlertController alertControllerWithTitle:@"Save transfer failed"
            message:nil preferredStyle:UIAlertControllerStyleAlert];
        [alert addAction:[UIAlertAction actionWithTitle:@"OK" style:UIAlertActionStyleDefault handler:nil]];
        [self.controller presentViewController:alert animated:YES completion:nil];
    }
}

- (void)pick:(BOOL)exporting {
    if (self.transfer || !self.controller.view.window || self.controller.presentedViewController) return;
    self.exporting = exporting;
    self.transfer = [NSURL fileURLWithPath:[NSTemporaryDirectory() stringByAppendingPathComponent:@"LWSMF.zip"]];
    [NSFileManager.defaultManager removeItemAtURL:self.transfer error:nil];
    if (!exporting) {
        UIDocumentPickerViewController *picker = [[UIDocumentPickerViewController alloc]
            initForOpeningContentTypes:@[UTTypeData] asCopy:NO];
        picker.delegate = self;
        [self.controller presentViewController:picker animated:YES completion:nil];
        return;
    }
    dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{
        struct stat info;
        const char *path = self.transfer.fileSystemRepresentation;
        BOOL ready = lwsmf_shell_export_save(path) && lstat(path, &info) == 0 && S_ISREG(info.st_mode) &&
            info.st_size > 0 && info.st_size <= archiveLimit;
        dispatch_async(dispatch_get_main_queue(), ^{
            if (!ready || !self.controller.view.window || self.controller.presentedViewController) {
                [self finishTransfer:NO];
                return;
            }
            UIDocumentPickerViewController *picker = [[UIDocumentPickerViewController alloc]
                initForExportingURLs:@[self.transfer] asCopy:YES];
            picker.delegate = self;
            [self.controller presentViewController:picker animated:YES completion:nil];
        });
    });
}

- (void)documentPickerWasCancelled:(UIDocumentPickerViewController *)picker {
    [self finishTransfer:YES];
}

- (void)documentPicker:(UIDocumentPickerViewController *)picker didPickDocumentsAtURLs:(NSArray<NSURL *> *)urls {
    if (self.exporting || urls.count != 1) {
        [self finishTransfer:self.exporting];
        return;
    }
    NSURL *source = urls.firstObject;
    dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{
        BOOL scoped = [source startAccessingSecurityScopedResource];
        __block BOOL staged = NO;
        NSFileCoordinator *coordinator = [[NSFileCoordinator alloc] initWithFilePresenter:nil];
        [coordinator coordinateReadingItemAtURL:source options:0 error:nil byAccessor:^(NSURL *local) {
            staged = stageSave(local, self.transfer);
        }];
        if (scoped) [source stopAccessingSecurityScopedResource];
        BOOL success = staged && lwsmf_shell_import_save(self.transfer.fileSystemRepresentation);
        dispatch_async(dispatch_get_main_queue(), ^{ [self finishTransfer:success]; });
    });
}
@end

void lwsmf_ios_attach(UIViewController *controller) {
    [current removeFromSuperview];
    LwsmfIosHost *host = [[LwsmfIosHost alloc] initWithFrame:controller.view.bounds];
    current = host;
    host.controller = controller;
    host.autoresizingMask = UIViewAutoresizingFlexibleWidth | UIViewAutoresizingFlexibleHeight;
    host.userInteractionEnabled = NO;
    [controller.view addSubview:host];
    [host safeAreaInsetsDidChange];
    [AVAudioSession.sharedInstance setCategory:AVAudioSessionCategoryPlayback error:nil];
    for (NSString *name in @[AVAudioSessionInterruptionNotification, AVAudioSessionRouteChangeNotification,
                              UIApplicationDidBecomeActiveNotification, UIApplicationWillResignActiveNotification,
                              UIApplicationDidReceiveMemoryWarningNotification]) {
        [NSNotificationCenter.defaultCenter addObserver:host selector:@selector(hostEvent:) name:name object:nil];
    }
    lwsmf_ios_refresh_lan();
    lwsmf_shell_on_lifecycle(UIApplication.sharedApplication.applicationState == UIApplicationStateActive ? 1 : 0);
    [host hostEvent:nil];
}

void lwsmf_ios_pick_save(bool exporting) {
    dispatch_async(dispatch_get_main_queue(), ^{ [current pick:exporting]; });
}
