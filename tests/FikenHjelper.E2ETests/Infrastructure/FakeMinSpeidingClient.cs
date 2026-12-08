using System.Collections.Concurrent;
using System.Net;
using FikenHjelper.Core.MinSpeiding;

namespace FikenHjelper.E2ETests.Infrastructure;

/// <summary>
/// Falsk Min speiding for ende-til-ende-tester. Gir et konfigurerbart arrangement (aldri demodata) med
/// syntetiske deltakere, uten nettverkskall. Kallene logges i <see cref="Calls"/>.
/// </summary>
public sealed class FakeMinSpeidingClient : IMinSpeidingClient
{
    public const string MoldeGroup = "Molde speidergruppe";
    public const string AukraGroup = "Aukra speidergruppe";
    public const string SunndalGroup = "Sunndal speidergruppe";
    public const string FraenaGroup = "Fræna speidergruppe";

    private readonly ConcurrentQueue<MinSpeidingCall> _calls = new();

    public FakeMinSpeidingClient()
    {
        Event = DefaultEvent();
    }

    /// <summary>Arrangementet som returneres. Prosjekt-ID (trimmet), tittel og om spørsmål er tilgjengelige settes som i ekte klient.</summary>
    public MinSpeidingEventLoadResult Event { get; set; }

    /// <summary>
    /// Tittel som returneres. Uten verdi brukes «Arrangement {prosjekt-ID}», som ekte parser gir uten spørsmålsnøkkel.
    /// </summary>
    public string? EventTitleOverride { get; set; }

    public IReadOnlyList<MinSpeidingCall> Calls => _calls.ToArray();

    public void Reset()
    {
        Event = DefaultEvent();
        EventTitleOverride = null;
        _calls.Clear();
    }

    public Task<MinSpeidingEventLoadResult> GetEventParticipantsAsync(
        string projectId,
        string participantsApiKey,
        string? questionsApiKey = null,
        string? baseUrlOverride = null,
        CancellationToken ct = default)
    {
        // Samme kontroller og meldinger som MinSpeidingClient.
        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new MinSpeidingApiException(HttpStatusCode.BadRequest, "Prosjekt-ID fra Min speiding må fylles ut.");
        }

        if (string.IsNullOrWhiteSpace(participantsApiKey))
        {
            throw new MinSpeidingApiException(HttpStatusCode.Unauthorized, "API-nøkkel for deltakerlisten (/project/get/participants) må fylles ut.");
        }

        var id = projectId.Trim();
        _calls.Enqueue(new MinSpeidingCall(id, participantsApiKey));
        return Task.FromResult(Event with
        {
            ProjectId = id,
            EventTitle = EventTitleOverride ?? $"Arrangement {id}",
            QuestionsEndpointAvailable = !string.IsNullOrWhiteSpace(questionsApiKey)
        });
    }

    /// <summary>
    /// Seks deltakere i fire grupper: Molde og Aukra har kunde i falsk Fiken, Sunndal har ingen (må opprettes),
    /// og Fræna har bare en deltaker til 0 kr. Pris 0 kr: «Stab». Medlemsnumre fra 900001.
    /// </summary>
    public static MinSpeidingEventLoadResult DefaultEvent()
    {
        EventParticipant Participant(int number, string first, string last, string group, long groupId, long feeId, string label, decimal price) => new(
            ParticipantKey: number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            MemberNo: number,
            FirstName: first,
            LastName: last,
            Email: $"{first}.{last}@example.no".ToLowerInvariant(),
            GroupName: group,
            GroupId: groupId,
            TroopName: "Tropp",
            FeeId: feeId,
            FeeLabel: label,
            FeeCategoryKey: $"fee:{feeId}",
            DetectedPriceNok: price,
            Cancelled: false,
            Confirmed: true,
            Attended: true,
            CheckedIn: false,
            RegistrationDate: "2026-10-12",
            Answers: new Dictionary<string, string>(),
            ExtraFields: new Dictionary<string, string>(),
            AvailableGroups: [new ParticipantGroupOption(group, groupId, "Primærgruppe")]);

        const string speider = "Speider (450 kr)";
        const string leder = "Leder (250 kr)";
        const string stab = "Stab (0 kr)";
        List<EventParticipant> participants =
        [
            Participant(900001, "Ingrid", "Vik", MoldeGroup, 601, 201, speider, 450m),
            Participant(900002, "Jonas", "Lie", MoldeGroup, 601, 201, speider, 450m),
            Participant(900003, "Marte", "Aas", AukraGroup, 602, 202, leder, 250m),
            Participant(900004, "Tobias", "Dahl", AukraGroup, 602, 203, stab, 0m),
            Participant(900005, "Hilde", "Roll", SunndalGroup, 603, 201, speider, 450m),
            Participant(900006, "Odd", "Strand", FraenaGroup, 604, 203, stab, 0m)
        ];
        FeeCategorySummary[] categories =
        [
            new("fee:201", 201, speider, 3, 450m),
            new("fee:202", 202, leder, 1, 250m),
            new("fee:203", 203, stab, 2, 0m)
        ];

        return new MinSpeidingEventLoadResult(
            ProjectId: "900001",
            EventTitle: "Arrangement 900001",
            Participants: participants,
            FeeCategories: categories,
            FeeLabels: new Dictionary<string, string> { ["201"] = speider, ["202"] = leder, ["203"] = stab },
            ExtraParticipantPropertyNames: [],
            QuestionsEndpointAvailable: false,
            IsDemoData: false);
    }
}

public sealed record MinSpeidingCall(string ProjectId, string ApiKey);
