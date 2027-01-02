using System;

namespace DynamicWindSolar.Systems
{
    internal sealed class WhatsNew
    {
        private const string LegacyRelease = "1.5.0";
        private const string BeforeLegacyRelease = "before " + LegacyRelease;
        private readonly string m_Release;
        private readonly string m_LastRunVersion;
        private bool m_Requested;

        internal WhatsNew(string release, string lastRunVersion = null)
        {
            m_Release = release;
            m_LastRunVersion = lastRunVersion;
            PreviousVersion = Version.TryParse(lastRunVersion, out var previous) ? previous.ToString() : null;
        }

        internal string PreviousVersion { get; }

        internal static int? CompareVersions(string left, string right) =>
            Version.TryParse(left, out var first) && Version.TryParse(right, out var second)
                ? first.CompareTo(second) : (int?)null;

        internal (string FirstVersion, string SeenVersion, WindBalanceNoticeStatus Eligibility, bool NeedsSave) PrepareStartup(
            string firstVersion, string seenVersion, WindBalanceNoticeStatus savedEligibility, bool hadSettings, bool hadWindBalance)
        {
            var eligibility = InitialEligibility(savedEligibility, hadSettings, hadWindBalance);
            bool legacyTransition = m_Release == LegacyRelease;
            if (!legacyTransition && !hadSettings && savedEligibility == WindBalanceNoticeStatus.Unchecked)
                eligibility = WindBalanceNoticeStatus.Ineligible;

            string first = firstVersion;
            if (string.IsNullOrWhiteSpace(first))
            {
                bool preLegacy = CompareVersions(PreviousVersion, LegacyRelease) < 0 ||
                    (hadSettings && (!hadWindBalance || eligibility == WindBalanceNoticeStatus.Eligible));
                first = preLegacy ? BeforeLegacyRelease : PreviousVersion ?? m_Release;
            }

            string seen = seenVersion;
            int? order = CompareVersions(PreviousVersion, m_Release);
            // Persist the news baseline with LastRunVersion so unread updates survive a restart at the menu.
            if (order < 0)
                seen = AcknowledgeThrough(seen, PreviousVersion);
            else if (order > 0 || (order == null && !legacyTransition))
                seen = AcknowledgedVersion(seen);

            return (first, seen, eligibility, !hadSettings || m_LastRunVersion != m_Release ||
                first != firstVersion || seen != seenVersion || eligibility != savedEligibility);
        }

        internal static WindBalanceNoticeStatus InitialEligibility(WindBalanceNoticeStatus saved, bool hadSettings, bool hadWindBalance)
        {
            if (saved != WindBalanceNoticeStatus.Unchecked)
                return saved;
            if (!hadSettings)
                return WindBalanceNoticeStatus.Unknown;
            return hadWindBalance ? WindBalanceNoticeStatus.Ineligible : WindBalanceNoticeStatus.Eligible;
        }

        internal (WindBalanceNoticeStatus Eligibility, string SeenVersion, string FirstVersion) ClassifyFirstCity(
            bool loadedSave, bool hasTurbines, string seenVersion, string firstVersion) =>
            loadedSave && hasTurbines ? (WindBalanceNoticeStatus.Eligible, seenVersion, BeforeLegacyRelease)
                : (WindBalanceNoticeStatus.Ineligible, AcknowledgeThrough(seenVersion, LegacyRelease), firstVersion);

        internal bool CanShow(bool cityLoaded, bool windBalancePending, bool showAfterUpdates, string seenVersion) =>
            cityLoaded && !windBalancePending && (m_Requested || (showAfterUpdates && IsNewRelease(seenVersion)));

        internal string AcknowledgedVersion(string seenVersion) => AcknowledgeThrough(seenVersion, m_Release);

        internal void Request() => m_Requested = true;
        internal void Dismiss() => m_Requested = false;

        private bool IsNewRelease(string seenVersion) => (CompareVersions(seenVersion, m_Release) ?? -1) < 0;

        private static string AcknowledgeThrough(string seenVersion, string release) =>
            (CompareVersions(seenVersion, release) ?? -1) < 0 ? release : seenVersion;
    }
}
