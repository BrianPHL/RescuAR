namespace RescuAR.MAUI;

public partial class AppShell : Shell
{
    public AppShell()
    {
        InitializeComponent();

        RegisterRoutes();
    }

    private static void RegisterRoutes()
    {
        // Prepare (single-segment routes prevent MAUI Shell from pushing PreparePage underneath subpages)
        Routing.RegisterRoute(
            "PreparePage",
            typeof(RescuAR.App.Views.Prepare.PreparePage));

        Routing.RegisterRoute(
            "ChecklistPage",
            typeof(RescuAR.App.Views.Prepare.ChecklistPage));

        Routing.RegisterRoute(
            "PASSPage",
            typeof(RescuAR.App.Views.Prepare.PASSPage));

        Routing.RegisterRoute(
            "AssessmentPage",
            typeof(RescuAR.App.Views.Prepare.AssessmentPage));

        Routing.RegisterRoute(
            "EvacuationCenterInfoPage",
            typeof(RescuAR.App.Views.Prepare.EvacuationCenterInfoPage));

        Routing.RegisterRoute(
            "HotlineDirectoryPage",
            typeof(RescuAR.App.Views.Prepare.HotlineDirectoryPage));

        Routing.RegisterRoute(
            "PreparednessGuidePage",
            typeof(RescuAR.App.Views.Prepare.PreparednessGuidePage));

        Routing.RegisterRoute(
            "PracticeARPage",
            typeof(RescuAR.App.Views.Prepare.PracticeARPage));

        Routing.RegisterRoute(
            "HistoricalPhotosPage",
            typeof(RescuAR.App.Views.Prepare.HistoricalPhotosPage));

        Routing.RegisterRoute(
            "DocumentaryVideosPage",
            typeof(RescuAR.App.Views.Prepare.DocumentaryVideosPage));

        Routing.RegisterRoute(
            "FloodTimelinePage",
            typeof(RescuAR.App.Views.Prepare.FloodTimelinePage));

        Routing.RegisterRoute(
            "PdfViewerPage",
            typeof(RescuAR.App.Views.Prepare.PdfViewerPage));

        // Legacy Prepare/* aliases (without a colliding "Prepare" route so Back returns directly to caller)
        Routing.RegisterRoute(
            "Prepare/Checklist",
            typeof(RescuAR.App.Views.Prepare.ChecklistPage));

        Routing.RegisterRoute(
            "Prepare/PASS",
            typeof(RescuAR.App.Views.Prepare.PASSPage));

        Routing.RegisterRoute(
            "Prepare/Assessment",
            typeof(RescuAR.App.Views.Prepare.AssessmentPage));

        Routing.RegisterRoute(
            "Prepare/EvacuationCenterInfo",
            typeof(RescuAR.App.Views.Prepare.EvacuationCenterInfoPage));

        Routing.RegisterRoute(
            "Prepare/HotlineDirectory",
            typeof(RescuAR.App.Views.Prepare.HotlineDirectoryPage));

        Routing.RegisterRoute(
            "Prepare/PreparednessGuide",
            typeof(RescuAR.App.Views.Prepare.PreparednessGuidePage));

        Routing.RegisterRoute(
            "Prepare/PracticeAR",
            typeof(RescuAR.App.Views.Prepare.PracticeARPage));

        // Reports
        Routing.RegisterRoute(
            "AdvisoryFeedPage",
            typeof(RescuAR.App.Views.Reports.AdvisoryFeedPage));

        Routing.RegisterRoute(
            "Dashboard/AdvisoryFeed",
            typeof(RescuAR.App.Views.Dashboard.AdvisoryFeedPage));

        Routing.RegisterRoute(
            "Reports/AdvisoryFeed",
            typeof(RescuAR.App.Views.Reports.AdvisoryFeedPage));

        Routing.RegisterRoute(
            "ReportDetails",
            typeof(RescuAR.App.Views.Reports.ReportDetailsPage));

        Routing.RegisterRoute(
            "NotificationsPage",
            typeof(RescuAR.App.Views.Reports.NotificationsPage));

        Routing.RegisterRoute("GeneralMap", typeof(RescuAR.App.Views.Map.MapPage));

        // Batch 6: Map / Safety Circle nested routes
        Routing.RegisterRoute(
            "SafetyCirclePage",
            typeof(RescuAR.App.Views.Map.SafetyCirclePage));

        Routing.RegisterRoute(
            "CircleChatPage",
            typeof(RescuAR.App.Views.Map.CircleChatPage));

        // Profile
        Routing.RegisterRoute(
            "ProfilePage",
            typeof(RescuAR.App.Views.Profile.ProfilePage));

        Routing.RegisterRoute(
            "PersonalInformationPage",
            typeof(RescuAR.App.Views.Profile.PersonalInformationPage));

        Routing.RegisterRoute(
            "HealthInformationPage",
            typeof(RescuAR.App.Views.Profile.HealthInformationPage));

        Routing.RegisterRoute(
            "SafetyCircleSettingsPage",
            typeof(RescuAR.App.Views.Profile.SafetyCircleSettingsPage));

        Routing.RegisterRoute(
            "EmergencyContactsPage",
            typeof(RescuAR.App.Views.Profile.EmergencyContactsPage));

        Routing.RegisterRoute(
            "AppSettingsPage",
            typeof(RescuAR.App.Views.Profile.AppSettingsPage));

        Routing.RegisterRoute(
            "HelpCenterPage",
            typeof(RescuAR.App.Views.Profile.HelpCenterPage));

        Routing.RegisterRoute(
            "PrivacyPolicyPage",
            typeof(RescuAR.App.Views.Profile.PrivacyPolicyPage));

        Routing.RegisterRoute(
            "TermsConditionsPage",
            typeof(RescuAR.App.Views.Profile.TermsConditionsPage));

        Routing.RegisterRoute(
            "SystemInformationPage",
            typeof(RescuAR.App.Views.Profile.SystemInformationPage));

        // Summary
        Routing.RegisterRoute(
            "SummaryPage",
            typeof(RescuAR.App.Views.Summary.SummaryPage));

        Routing.RegisterRoute(
            "AreaStatusSummaryPage",
            typeof(RescuAR.App.ViewModels.Summary.AreaStatusPage));

        // Batch 4: flood preparedness content
        Routing.RegisterRoute(
            "Prepare/FloodHistory",
            typeof(RescuAR.App.Views.Prepare.FloodHistoryPage));

        Routing.RegisterRoute(
            "FloodHistoryPage",
            typeof(RescuAR.App.Views.Prepare.FloodHistoryPage));

        Routing.RegisterRoute(
            "Prepare/HistoricalPhotos",
            typeof(RescuAR.App.Views.Prepare.HistoricalPhotosPage));

        Routing.RegisterRoute(
            "Prepare/DocumentaryVideos",
            typeof(RescuAR.App.Views.Prepare.DocumentaryVideosPage));

        Routing.RegisterRoute(
            "Prepare/FloodTimeline",
            typeof(RescuAR.App.Views.Prepare.FloodTimelinePage));

        // PDF Viewer for Disaster Safety Guide
        Routing.RegisterRoute(
            "Prepare/PdfViewer",
            typeof(RescuAR.App.Views.Prepare.PdfViewerPage));
    }
}
