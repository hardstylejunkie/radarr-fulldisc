using FluentMigrator;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace NzbDrone.Core.Datastore.Migration
{
    // Numbered far above upstream (242 at fork time) so a future upstream migration
    // can never collide with it on rebase.
    [Migration(1000)]
    public class add_disctype_to_moviefiles : NzbDroneMigrationBase
    {
        protected override void MainDbUpgrade()
        {
            Alter.Table("MovieFiles").AddColumn("DiscType").AsInt32().NotNullable().WithDefaultValue(0);
        }
    }
}
