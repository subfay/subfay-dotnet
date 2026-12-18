using Foundation;
using UIKit;

UIApplication.Main(args, null, typeof(LinkCheck.AppDelegate));

namespace LinkCheck
{
    [Register("AppDelegate")]
    public class AppDelegate : UIApplicationDelegate
    {
        public override UIWindow? Window { get; set; }

        public override bool FinishedLaunching(UIApplication application, NSDictionary? launchOptions)
        {
            // Touches the store so the StoreKit bridge and its native calls are kept.
            _ = Subfay.Maui.SubfayStore.Instance.GetProductsAsync(new[] { "check" });
            return true;
        }
    }
}
