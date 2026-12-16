using KenticoMigrator.Kentico;

namespace KenticoMigrator.Tests.Kentico;

public sealed class CultureChoiceTests
{
    [Fact]
    public void Single_culture_site_without_a_configured_culture_reads_everything()
    {
        Assert.Null(KenticoSqlReader.ChooseCulture(["en-US"], null));
        Assert.Null(KenticoSqlReader.ChooseCulture([], null));
    }

    [Fact]
    public void Several_cultures_without_a_configured_one_name_them_and_the_profile_key()
    {
        var ex = Assert.Throws<SourceSetupException>(() => KenticoSqlReader.ChooseCulture(["en-US", "es-ES"], null));

        Assert.Equal("The site has 2 cultures (en-US, es-ES); set \"culture\" in the profile to the one to migrate.", ex.Message);
    }

    [Fact]
    public void Configured_culture_is_matched_without_regard_to_case_and_returned_in_the_database_spelling()
    {
        Assert.Equal("es-ES", KenticoSqlReader.ChooseCulture(["en-US", "es-ES"], "ES-es"));
        Assert.Equal("en-US", KenticoSqlReader.ChooseCulture(["en-US"], "en-us"));
    }

    [Fact]
    public void Configured_culture_without_pages_is_rejected()
    {
        var ex = Assert.Throws<SourceSetupException>(() => KenticoSqlReader.ChooseCulture(["en-US", "es-ES"], "de-DE"));

        Assert.Equal("Culture 'de-DE' from the profile has no pages; the site has en-US, es-ES.", ex.Message);
    }
}
