// The iOS share sheet behind ShareService (#463). Both entry points return 1 when the sheet was presented, 0 when
// there was no view controller to present from.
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

extern "C" int NexusShareText(const char* text)
{
    return NexusPresentShare(@[ [NSString stringWithUTF8String:text] ]);
}

extern "C" int NexusShareFile(const char* path)
{
    return NexusPresentShare(@[ [NSURL fileURLWithPath:[NSString stringWithUTF8String:path]] ]);
}
