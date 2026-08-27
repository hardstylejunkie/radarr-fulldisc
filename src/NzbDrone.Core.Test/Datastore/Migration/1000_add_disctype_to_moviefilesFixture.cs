using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Common.Serializer;
using NzbDrone.Core.Datastore.Migration;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.Datastore.Migration
{
    [TestFixture]
    public class add_disctype_to_moviefilesFixture : MigrationTest<add_disctype_to_moviefiles>
    {
        [Test]
        public void should_default_existing_movie_files_to_disctype_none()
        {
            var db = WithMigrationTestDb(c =>
            {
                c.Insert.IntoTable("MovieFiles").Row(new
                {
                    Id = 1,
                    MovieId = 1,
                    RelativePath = "Movie (2022)/Movie (2022) Bluray-1080p.mkv",
                    Quality = new { }.ToJson(),
                    IndexerFlags = 0,
                    Size = 0,
                    DateAdded = DateTime.UtcNow,
                    Languages = new List<int> { 1 }.ToJson()
                });
            });

            var files = db.Query<MovieFile1000>("SELECT \"Id\", \"RelativePath\", \"DiscType\" FROM \"MovieFiles\"");

            files.Should().HaveCount(1);
            files.First().DiscType.Should().Be(0);
        }
    }

    public class MovieFile1000
    {
        public int Id { get; set; }
        public string RelativePath { get; set; }
        public int DiscType { get; set; }
    }
}
