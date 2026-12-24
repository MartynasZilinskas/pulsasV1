namespace Pulsas.TrafficGenerator.Simulation;

// Model forwarding membership separately from the MQTT feed of an observer. Each
// county has one city cluster; regional floods can also cross its relay corridors.
internal class LithuaniaChat(int seed)
{
    private static readonly Dictionary<string, string[]> Regions = new()
    {
        ["#vno"] =
        [
            "Vilnius",
            "Utena",
            "Molėtai",
            "Širvintos",
            "Ukmergė",
            "Anykščiai",
            "Elektrėnai",
        ],
        ["#kun"] =
        [
            "Kaunas",
            "Alytus",
            "Marijampolė",
            "Prienai",
            "Jonava",
            "Kėdainiai",
            "Ariogala",
            "Raseiniai",
        ],
        ["#plq"] =
        [
            "Klaipėda",
            "Telšiai",
            "Tauragė",
            "Gargždai",
            "Plungė",
            "Šilutė",
            "Rietavas",
            "Kryžkalnis",
        ],
        ["#sqq"] =
        [
            "Šiauliai",
            "Panevėžys",
            "Radviliškis",
            "Kuršėnai",
            "Baisogala",
            "Kelmė",
            "Kupiškis",
        ],
    };

    internal record Message(string City, string Channel, string? Scope, string Text)
    {
        public bool InScope(string node)
        {
            if (Scope is null or "#lt" or "#eu")
            {
                return true;
            }
            var station = node.Split(' ', 2)[0];
            return Regions.TryGetValue(Scope, out var stations)
                ? stations.Contains(station)
                : station == City;
        }
    }

    private record Channel(string City, string Name, string? Scope, string First, string Second);

    private readonly Random random = new(seed);
    private readonly Channel[] channels =
    [
        new(
            "Vilnius",
            "#vilnius",
            "#va",
            "Nuo Gedimino kalno girdžiu abu kartotuvus.",
            "Kas šiandien Užupyje su stotele?"
        ),
        new(
            "Kaunas",
            "#kaunas",
            "#ka",
            "Susitinkam prie Santakos tilto?",
            "Nuo Aleksoto girdžiu centrą."
        ),
        new(
            "Klaipėda",
            "#klaipeda",
            "#la",
            "Iš Smiltynės signalas stiprus.",
            "Ar keltas jau pasiekė kitą krantą?"
        ),
        new(
            "Šiauliai",
            "#siauliai",
            "#sa",
            "Prie Talkšos ežero ryšys stabilus.",
            "Kas girdi mane nuo Salduvės?"
        ),
        new(
            "Panevėžys",
            "#panevezys",
            "#pa",
            "Prie Senvagės užtenka mažos galios.",
            "Išbandysiu ryšį prie Nevėžio."
        ),
        new(
            "Utena",
            "#utena",
            "#ua",
            "Prie Dauniškio parko žinutės ateina iškart.",
            "Kas girdi prie Vyžuonos?"
        ),
        new(
            "Alytus",
            "#alytus",
            "#aa",
            "Nuo Baltosios rožės tilto girdžiu centrą.",
            "Pasimatysim prie Nemuno?"
        ),
        new(
            "Marijampolė",
            "#marijampole",
            "#ma",
            "Stotelė prie Šešupės jau veikia.",
            "Parke ryšys geresnis nei namie."
        ),
        new(
            "Tauragė",
            "#taurage",
            "#ta",
            "Prie Jūros tilto girdžiu abu krantus.",
            "Kas atsilieps nuo pilies?"
        ),
        new(
            "Telšiai",
            "#telsiai",
            "#ea",
            "Apeisiu Masčio ežerą su nauja stotele.",
            "Prie amfiteatro girdžiu puikiai."
        ),
        new(
            "Utena",
            "#rytu-lietuva",
            "#vno",
            "Ar Molėtai girdi Uteną?",
            "Vilniau, ar ateina mano žinutės?"
        ),
        new(
            "Alytus",
            "#pietu-lietuva",
            "#kun",
            "Per Prienus vėl girdžiu Kauną.",
            "Marijampole, ar girdite Alytų?"
        ),
        new(
            "Telšiai",
            "#vakaru-lietuva",
            "#plq",
            "Kas pajūryje priima žinutes iš Žemaitijos?",
            "Kaip girdisi per Plungę?"
        ),
        new(
            "Panevėžys",
            "#siaures-lietuva",
            "#sqq",
            "Šiauliai, ar girdite per Radviliškį?",
            "Sveikinimai šiaurės kaimynams!"
        ),
        new(
            "Kaunas",
            "Public",
            "#lt",
            "Labas! Čia mano pirmoji žinutė. Ar matot?",
            "Sveiki prisijungę 👋"
        ),
        new(
            "Telšiai",
            "#lietuva",
            "#lt",
            "Kas savaitgalį keliaus prie jūros?",
            "Kur planuojam kitą susitikimą?"
        ),
        new(
            "Tauragė",
            "#iranga",
            "#lt",
            "Kokią anteną dedat ant automobilio?",
            "Kiek laiko veikia jūsų akumuliatorius?"
        ),
        new(
            "Panevėžys",
            "#bot",
            "#lt",
            "Orų stotelė: silpnas vėjas iš vakarų.",
            "Stotelė prisijungė, jutikliai veikia."
        ),
        new(
            "Vilnius",
            "#eu",
            "#eu",
            "Hello from Lithuania! Anyone listening in Poland?",
            "Good evening from Vilnius!"
        ),
        new(
            "Šiauliai",
            "#baltics",
            "#eu",
            "Sveiki, Latvija! Greetings from Šiauliai.",
            "Can anyone hear us in Riga?"
        ),
        new(
            "Kaunas",
            "#testing",
            "#kun",
            "Ar matosi lietuviškos raidės ąčęė?",
            "Vietinis ryšio bandymas."
        ),
        new(
            "Kaunas",
            "#hamradio",
            "#lt",
            "Kas šį vakarą dirbs 2 metrų ruože?",
            "Ar kas bandė naują dipolį? 73!"
        ),
        new(
            "Vilnius",
            "#emergency",
            "#lt",
            "PRATYBOS. Bandomoji žinutė, pagalbos nereikia.",
            "PRATYBOS. Ryšio patikra baigta, pavojaus nėra."
        ),
        new(
            "Klaipėda",
            "#wardriving",
            null,
            "Ryšio matavimas prie uosto.",
            "Tikrinamas maršrutas iki perkėlos."
        ),
    ];

    internal IEnumerable<Message> ForRound(int phase)
    {
        // Shuffle without replacement so even a short default run exercises every channel.
        if (phase == 0)
        {
            random.Shuffle(channels);
        }
        for (var i = 2 * phase; i < 2 * phase + 2; i++)
        {
            var channel = channels[i];
            var text = random.Next(2) == 0 ? channel.First : channel.Second;
            yield return new(channel.City, channel.Name, channel.Scope, text);
        }
        if (phase % 4 == 0)
        {
            // Same source during the corridor outage for a comparable national route.
            yield return new(
                "Vilnius",
                "#test",
                "#lt",
                $"Ryšio patikra {random.Next(1000, 10000)}. Kas girdi?"
            );
        }
        else if (phase % 2 == 0)
        {
            var city = channels[random.Next(2 * phase, 2 * phase + 2)].City;
            yield return new(
                city,
                "#lietuva",
                "#lt",
                $"Girdžiu {random.Next(2, 15)} kartotuvus. Kaip pas jus?"
            );
        }
    }
}
