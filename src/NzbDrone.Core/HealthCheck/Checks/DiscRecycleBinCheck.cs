using NzbDrone.Common.Extensions;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Configuration.Events;
using NzbDrone.Core.Localization;

namespace NzbDrone.Core.HealthCheck.Checks
{
    [CheckOn(typeof(ConfigSavedEvent))]
    public class DiscRecycleBinCheck : HealthCheckBase
    {
        private readonly IConfigService _configService;

        public DiscRecycleBinCheck(IConfigService configService, ILocalizationService localizationService)
            : base(localizationService)
        {
            _configService = configService;
        }

        public override HealthCheck Check()
        {
            if (!_configService.ImportDiscReleases || !_configService.DiscAutoUpgrade)
            {
                return new HealthCheck(GetType());
            }

            if (_configService.RecycleBin.IsNullOrWhiteSpace())
            {
                return new HealthCheck(GetType(),
                    HealthCheckResult.Warning,
                    HealthCheckReason.DiscRecycleBinMissing,
                    _localizationService.GetLocalizedString("DiscRecycleBinMissingHealthCheck"),
                    "#disc-recycle-bin");
            }

            return new HealthCheck(GetType());
        }
    }
}
