using System.Xml;
using System.Xml.Serialization;
using Jellyfin.Plugin.KasuMeta.Configuration;
using Jellyfin.Plugin.KasuMeta.Storage;
using Jellyfin.Plugin.KasuMeta.Tests.Support;

namespace Jellyfin.Plugin.KasuMeta.Tests.Configuration;

public class CustomProviderRulesTests
{
    private static IReadOnlyList<string> ProblemsOf(CustomProvider provider) =>
        CustomProviderRules.Problems(new PluginConfiguration { CustomProviders = [provider] }, provider);

    [Fact]
    public void The_samples_are_valid()
    {
        Assert.Empty(ProblemsOf(SampleProviders.PerLocale()));
        Assert.Empty(ProblemsOf(SampleProviders.Single()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("My-API")]
    [InlineData("1api")]
    [InlineData("my api")]
    [InlineData("my;api")]
    [InlineData("tmdb")]
    [InlineData("manual")]
    [InlineData("dictionary")]
    public void Rejects_bad_and_reserved_ids(string id)
    {
        var provider = SampleProviders.PerLocale();
        provider.Id = id;

        Assert.Contains(ProblemsOf(provider), p => p.Contains("id", StringComparison.Ordinal));
    }

    [Fact]
    public void Two_providers_with_one_id_are_both_invalid()
    {
        var config = new PluginConfiguration { CustomProviders = [SampleProviders.PerLocale(), SampleProviders.PerLocale()] };

        Assert.Empty(CustomProviderRules.Valid(config));
    }

    [Theory]
    [InlineData("ftp://api.example.com/{id:Tmdb}?l={locale}", "http(s)")]
    [InlineData("/relative/{id:Tmdb}?l={locale}", "http(s)")]
    [InlineData("https://api.example.com/{id}?l={locale}", "provider name")]
    [InlineData("https://api.example.com/{id:Tmdb}?l={locale}&s={season}", "{season}")]
    [InlineData("https://api.example.com/{id:Tmdb}?l={locale}&x={nope}", "{nope}")]
    [InlineData("https://api.example.com/{id:Tmdb}", "no {locale}")]
    public void Checks_url_templates(string template, string problem)
    {
        var provider = SampleProviders.PerLocale();
        provider.MovieUrl = template;

        Assert.Contains(ProblemsOf(provider), p => p.Contains(problem, StringComparison.Ordinal));
    }

    [Fact]
    public void A_locale_header_stands_in_for_a_locale_placeholder()
    {
        var provider = SampleProviders.PerLocale();
        provider.MovieUrl = "https://api.example.com/movie/{id:Imdb}";
        provider.LocaleHeader = "Accept-Language";

        Assert.Empty(ProblemsOf(provider));
    }

    [Fact]
    public void Single_mode_needs_the_translations_paths_and_no_locale_placeholders()
    {
        var provider = SampleProviders.Single();
        provider.TranslationsPath = string.Empty;
        provider.MovieUrl += "?language={locale}";

        var problems = ProblemsOf(provider);

        Assert.Contains(problems, p => p.Contains("translations path", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("single mode sends one request", StringComparison.Ordinal));
    }

    [Fact]
    public void Checks_paths_auth_headers_and_images()
    {
        var provider = SampleProviders.PerLocale();
        provider.NamePath = "data..title";
        provider.AuthName = "Bad Header";
        provider.Headers = [new CustomHeader { Name = "X-Trace", Value = "a\r\nInjected: 1" }];
        provider.Images = [new CustomImageMapping { ImageType = "Banner", UrlPath = "x" }];
        provider.ImageBaseUrl = "img.example.com";

        var problems = ProblemsOf(provider);

        Assert.Contains(problems, p => p.Contains("title path", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("key's header name", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("line break", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("'Banner'", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("image base URL", StringComparison.Ordinal));
    }

    [Fact]
    public void A_provider_mapping_nothing_is_invalid()
    {
        var provider = new CustomProvider { Id = "empty", MovieUrl = "https://api.example.com/{id:Tmdb}?l={locale}" };

        Assert.Contains(ProblemsOf(provider), p => p.Contains("Map at least one", StringComparison.Ordinal));
    }

    [Fact]
    public void Maps_categories_from_its_paths()
    {
        var provider = SampleProviders.PerLocale();

        Assert.True(CustomProviderRules.Maps(provider, MetadataCategories.Name));
        Assert.True(CustomProviderRules.Maps(provider, MetadataCategories.Genres));
        Assert.True(CustomProviderRules.Maps(provider, MetadataCategories.Tags)); // English tags only
        Assert.False(CustomProviderRules.Maps(provider, MetadataCategories.Tagline));
        Assert.True(CustomProviderRules.Maps(provider, MetadataCategories.OfImage(LocalizedImageTypes.Primary)));
        Assert.False(CustomProviderRules.Maps(provider, MetadataCategories.OfImage(LocalizedImageTypes.Logo)));
    }

    [Fact]
    public void Usable_needs_it_on_and_keyed_when_it_sends_a_key()
    {
        var provider = SampleProviders.PerLocale();
        var config = new PluginConfiguration { CustomProviders = [provider] };
        Assert.True(CustomProviderRules.IsUsable(config, "myapi"));

        provider.Enabled = false;
        Assert.False(CustomProviderRules.IsUsable(config, "myapi"));

        provider.Enabled = true;
        provider.ApiKey = " ";
        Assert.False(CustomProviderRules.IsUsable(config, "myapi"));

        provider.AuthPlacement = CustomProviderOptions.AuthNone;
        Assert.True(CustomProviderRules.IsUsable(config, "myapi")); // sends no key now
    }

    [Fact]
    public void The_hash_follows_the_mapping_not_the_key_name_switch_or_rate()
    {
        var provider = SampleProviders.PerLocale();
        var hash = CustomProviderRules.Hash(provider);

        provider.ApiKey = "another";
        provider.Name = "Renamed";
        provider.Enabled = false;
        provider.RequestsPerMinute = 5;
        Assert.Equal(hash, CustomProviderRules.Hash(provider));

        provider.NamePath = "data.name";
        Assert.NotEqual(hash, CustomProviderRules.Hash(provider));
    }

    [Fact]
    public void Survives_jellyfins_xml_serializer()
    {
        var config = new PluginConfiguration { CustomProviders = [SampleProviders.PerLocale(), SampleProviders.Single()] };
        config.CustomProviders[0].Headers = [new CustomHeader { Name = "X-Client", Value = "kasumeta" }];
        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var writer = new StringWriter();
        serializer.Serialize(writer, config);

        var back = (PluginConfiguration)serializer.Deserialize(SafeReader(writer.ToString()))!;

        Assert.Equal(2, back.CustomProviders.Length);
        Assert.Equal("Bearer {apiKey}", back.CustomProviders[0].AuthValue);
        Assert.Equal("kasumeta", Assert.Single(back.CustomProviders[0].Headers).Value);
        Assert.Equal("data.posters[*]", Assert.Single(back.CustomProviders[0].Images).ListPath);
        Assert.Equal(CustomProviderRules.Hash(config.CustomProviders[1]), CustomProviderRules.Hash(back.CustomProviders[1]));
    }

    [Fact]
    public void Old_configuration_files_load_with_no_custom_providers()
    {
        const string Xml = """
            <?xml version="1.0"?>
            <PluginConfiguration xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
              <TmdbApiKey>k</TmdbApiKey>
            </PluginConfiguration>
            """;
        var config = (PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(SafeReader(Xml))!;

        Assert.Empty(config.CustomProviders);
    }

    private static XmlReader SafeReader(string xml) =>
        XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
}
