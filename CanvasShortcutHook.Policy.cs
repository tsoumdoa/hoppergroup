using System.Linq;
using System.Windows.Forms;

namespace Hopper.CanvasInput
{
    internal sealed partial class CanvasShortcutHook
    {
        private void ObserveKey(Keys key, int message)
        {
            if (key != Keys.G || !ObservedKeyInScope(message) || !_registrations.Any(registration => registration.Eligible(key)))
                Reset();
        }

        private Registration FindOwner(Keys key) =>
            _registrations.FirstOrDefault(registration => registration.Eligible(key));

        private void ResetForKeyUp(Keys key)
        {
            if (key != Keys.G) Reset();
        }
    }
}
