// The iOS share sheet behind ShareService (#463). Both entry points return 1 when the sheet was presented, 0 when
// there was no view controller to present from or the text or path was not valid UTF-8.
#import <UIKit/UIKit.h>

extern "C" UIViewController* UnityGetGLViewController(void);

static int NexusPresentShare(NSArray* items)
{
    __block int presented = 0;
    void (^present)(void) = ^{
        UIViewController* top = UnityGetGLViewController();
        while (top.presentedViewController != nil) top = top.presentedViewController;
        if (top == nil) return;

        UIActivityViewController* sheet = [[UIActivityViewController alloc] initWithActivityItems:items applicationActivities:nil];
        // iPad shows the sheet as a popover, which throws without an anchor: the centre of the game view, no arrow
        UIPopoverPresentationController* popover = sheet.popoverPresentationController;
        if (popover != nil)
        {
            popover.sourceView = top.view;
            popover.sourceRect = CGRectMake(CGRectGetMidX(top.view.bounds), CGRectGetMidY(top.view.bounds), 0, 0);
            popover.permittedArrowDirections = (UIPopoverArrowDirection)0;
        }
        [top presentViewController:sheet animated:YES completion:nil];
        presented = 1;
    };
    if ([NSThread isMainThread]) present();
    else dispatch_sync(dispatch_get_main_queue(), present);
    return presented;
}

// A string that is not valid UTF-8 gives nil, and an array literal with nil throws an NSException the C# side cannot catch.
extern "C" int NexusShareText(const char* text)
{
    NSString* value = text != NULL ? [NSString stringWithUTF8String:text] : nil;
    if (value == nil) return 0;
    return NexusPresentShare(@[ value ]);
}

extern "C" int NexusShareFile(const char* path)
{
    NSString* value = path != NULL ? [NSString stringWithUTF8String:path] : nil;
    if (value == nil) return 0;
    return NexusPresentShare(@[ [NSURL fileURLWithPath:value] ]);
}
