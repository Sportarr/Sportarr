import { Link, Outlet, useLocation, useNavigate } from 'react-router-dom';
import { useQueryClient } from '@tanstack/react-query';
import { toast } from 'sonner';
import { useSystemStatus, useSystemHealth, useActivityCounts, type SystemHealthCheck } from '../api/hooks';
import {
  TrophyIcon as TrophySolidIcon,
  CalendarIcon as CalendarSolidIcon,
  ClockIcon as ClockSolidIcon,
  SignalIcon as SignalSolidIcon,
  Cog6ToothIcon as Cog6ToothSolidIcon,
  ServerIcon as ServerSolidIcon,
} from '@heroicons/react/24/solid';
import NavIcon from './NavIcon';
import { useNavTarget, setNavTarget, setNavTargetFromClick } from '../hooks/useNavTarget';
import { preloadRoute } from '../utils/preloadRoute';
import { getImageUrl } from '../utils/request';
import { apiGet, apiPost } from '../utils/api';
import {
  TrophyIcon,
  CalendarIcon,
  ClockIcon,
  Cog6ToothIcon,
  ServerIcon,
  ChevronDownIcon,
  ExclamationCircleIcon,
  SignalIcon,
  ArrowRightOnRectangleIcon,
  HeartIcon,
} from '@heroicons/react/24/outline';
import { Suspense, useState, useEffect, useRef } from 'react';
import FooterStatusBar from './FooterStatusBar';
import MobileTabBar from './MobileTabBar';
import OnboardingWizard from './OnboardingWizard';
import { useAuth } from '../contexts/AuthContext';
import { SETTINGS_PAGES } from '../pages/settings/settingsPages';
import { useResolvedTheme } from '../hooks/useTheme';
import { useIsDesktopLayout } from '../hooks/useCompactView';

interface MenuItem {
  label: string;
  icon: React.ComponentType<{ className?: string }>;
  activeIcon: React.ComponentType<{ className?: string }>;
  path?: string;
  children?: { label: string; path: string }[];
  badge?: number;
}

/** Shown in the content area while a page's chunk is on its way. */
function PageFallback() {
  return (
    <div className="flex h-[60vh] w-full items-center justify-center">
      <div className="h-8 w-8 animate-spin rounded-full border-b-2 border-red-600" />
    </div>
  );
}

export default function Layout() {
  const location = useLocation();
  const wideScreen = useIsDesktopLayout();
  const navPath = useNavTarget();
  // The lockup is a flat image, so it cannot pick up the palette the way
  // text does. Each theme gets the artwork drawn in its own ink.
  const lockupFile = useResolvedTheme() === 'light'
    ? 'logo-lockup-animated.svg'
    : 'logo-lockup-animated-white.svg';
  const navigate = useNavigate();
  const { data: systemStatus } = useSystemStatus();
  const { data: activityCounts } = useActivityCounts();
  const { isAuthDisabled, isExternalAuth, logout } = useAuth();
  // With External sign-in the reverse proxy holds the session, so Sportarr
  // cannot sign the user out.
  const canSignOut = !isAuthDisabled && !isExternalAuth;
  const [expandedMenus, setExpandedMenus] = useState<string[]>(['Library']);
  const [settingsMenuOpen, setSettingsMenuOpen] = useState(false);

  // First-run setup guide: show it once when the install isn't set up yet and
  // the user hasn't dismissed it. Runs once when the shell mounts.
  const [showOnboarding, setShowOnboarding] = useState(false);
  const [isFirstRunGuide, setIsFirstRunGuide] = useState(false);
  const manualGuideOpenedRef = useRef(false);
  useEffect(() => {
    if (localStorage.getItem('sportarr.onboardingDismissed') === '1') return;
    let cancelled = false;
    (async () => {
      try {
        const res = await apiGet('/api/onboarding/status');
        if (!res.ok) return;
        const status = await res.json();
        // The server remembers a dismissal, so a guide closed on one machine
        // stays closed on every other machine and browser.
        if (!cancelled && !manualGuideOpenedRef.current && status
          && status.isReady === false && status.dismissed !== true) {
          setIsFirstRunGuide(!status.hasRootFolder && !status.hasDownloadClient
            && !status.hasEnabledIndexer && !status.hasIptvSource
            && status.monitoredLeagueCount === 0);
          setShowOnboarding(true);
        }
      } catch {
        // If the check fails, just don't show the guide.
      }
    })();
    return () => { cancelled = true; };
  }, []);

  // Manual reopen (the "Run Setup Guide" button on System Health). Works
  // regardless of the dismissed flag or how configured the install is -
  // the guide hydrates from current settings and shows what's already set.
  useEffect(() => {
    const open = () => {
      manualGuideOpenedRef.current = true;
      setIsFirstRunGuide(false);
      setShowOnboarding(true);
    };
    window.addEventListener('sportarr:open-setup-guide', open);
    return () => window.removeEventListener('sportarr:open-setup-guide', open);
  }, []);

  // Safety net: Clean up any lingering inert attributes on route change
  // This should rarely be needed now that modals use stable ref data
  useEffect(() => {
    // Immediate cleanup
    document.querySelectorAll('[inert]').forEach((el) => {
      el.removeAttribute('inert');
    });
    // Delayed cleanup to catch any attributes set after initial render
    const timeoutId = setTimeout(() => {
      document.querySelectorAll('[inert]').forEach((el) => {
        el.removeAttribute('inert');
      });
    }, 100);
    return () => clearTimeout(timeoutId);
  }, [location.pathname]);

  // Clean up inert on initial mount (handles page refresh scenarios)
  useEffect(() => {
    document.querySelectorAll('[inert]').forEach((el) => {
      el.removeAttribute('inert');
    });
  }, []);

  // Define menu items first so they're available in useEffect
  const menuItems: MenuItem[] = [
    {
      label: 'Library',
      icon: TrophyIcon,
      activeIcon: TrophySolidIcon,
      path: '/leagues',
      children: [
        { label: 'Leagues', path: '/leagues' },
        { label: 'Add League', path: '/add-league/search' },
        { label: 'Follow', path: '/add-team/search' },
        { label: 'Import', path: '/library-import' },
      ],
    },
    { label: 'Calendar', icon: CalendarIcon, activeIcon: CalendarSolidIcon, path: '/calendar' },
    { label: 'Activity', icon: ClockIcon, activeIcon: ClockSolidIcon, path: '/activity', badge: activityCounts ? ((activityCounts.queueCount + (activityCounts.pendingImportCount ?? 0)) || undefined) : undefined },
    {
      label: 'IPTV',
      icon: SignalIcon,
      activeIcon: SignalSolidIcon,
      path: '/iptv',
      children: [
        { label: 'Guide', path: '/iptv/guide' },
        { label: 'Channels', path: '/iptv/channels' },
        { label: 'Recordings', path: '/iptv/recordings' },
        { label: 'Options', path: '/iptv/settings' },
      ],
    },
    {
      label: 'Settings',
      icon: Cog6ToothIcon,
      activeIcon: Cog6ToothSolidIcon,
      path: '/settings',
      children: [
        { label: 'Media Management', path: '/settings/mediamanagement' },
        { label: 'Profiles', path: '/settings/profiles' },
        { label: 'Quality', path: '/settings/quality' },
        { label: 'Indexers', path: '/settings/indexers' },
        { label: 'Import Lists', path: '/settings/importlists' },
        { label: 'Download Clients', path: '/settings/downloadclients' },
        { label: 'Notifications', path: '/settings/notifications' },
        { label: 'Local Metadata', path: '/settings/metadata' },
        { label: 'General', path: '/settings/general' },
        { label: 'UI', path: '/settings/ui' },
        { label: 'Tags', path: '/settings/tags' },
      ],
    },
    {
      label: 'System',
      icon: ServerIcon,
      activeIcon: ServerSolidIcon,
      path: '/system',
      children: [
        { label: 'Status', path: '/system/status' },
        { label: 'Health', path: '/system/health' },
        { label: 'Tasks', path: '/system/tasks' },
        { label: 'Stats', path: '/system/stats' },
        { label: 'Backup', path: '/system/backup' },
        { label: 'Updates', path: '/system/updates' },
        { label: 'Log Files', path: '/system/logs' },
        { label: 'Support', path: '/support' },
      ],
    },
  ];

  const toggleMenu = (label: string) => {
    setExpandedMenus((prev) =>
      prev.includes(label) ? prev.filter((m) => m !== label) : [...prev, label]
    );
  };

  // Helper to clean up inert attributes before navigation
  const cleanupInertAttributes = () => {
    document.querySelectorAll('[inert]').forEach((el) => {
      el.removeAttribute('inert');
    });
  };

  const handleMenuClick = (item: MenuItem, e: React.MouseEvent) => {
    // Clean up any lingering inert attributes that might block navigation
    cleanupInertAttributes();

    // If already on this section's path, just toggle without navigating
    if (item.path && location.pathname === item.path) {
      toggleMenu(item.label);
      e.preventDefault();
      return;
    }

    // If clicking on an expanded menu while on a child path, collapse it
    if (expandedMenus.includes(item.label) && item.children?.some(child => location.pathname === child.path)) {
      toggleMenu(item.label);
      e.preventDefault();
      return;
    }

    // Toggle the dropdown
    toggleMenu(item.label);
    // Navigate to the path if it exists
    if (item.path) {
      setNavTarget(item.path);
      navigate(item.path);
    }
  };

  const isActive = (path?: string, children?: { path: string }[]) => {
    if (path) return navPath === path || navPath.startsWith(`${path}/`);
    if (children) {
      return children.some((child) => navPath === child.path || navPath.startsWith(`${child.path}/`));
    }
    return false;
  };

  // Auto-collapse dropdowns when navigating to a different top-level section
  useEffect(() => {
    // Find which top-level menu section the current path belongs to
    const currentSection = menuItems.find((item) => {
      // Check if current path matches the item's path
      if (item.path && location.pathname === item.path) return true;
      // Check if current path matches any of the item's children
      if (item.children) {
        return item.children.some((child) =>
          location.pathname === child.path || location.pathname.startsWith(`${child.path}/`)
        );
      }
      return false;
    });

    // If we're in a section, keep only that section expanded
    if (currentSection) {
      setExpandedMenus(currentSection.children ? [currentSection.label] : []);
    }

    // Route changes always dismiss the settings pill
    setSettingsMenuOpen(false);

    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [location.pathname]);

  return (
    /* 100dvh (inline) tracks the phone's real visible viewport as the URL bar
       collapses; browsers without dvh ignore the invalid inline value and fall
       back to the h-screen class. With plain 100vh the shell was taller than
       the visible area on mobile, so the document gained its own scroll on
       top of <main>'s - the "swipe twice to reach the ends" bug.

       The sidebar is 256px wide, which a tablet cannot spare. It left the
       month calendar about 500px for a grid that needs 900, so three days of
       the week sat off the right edge behind a scroll with no scrollbar to
       hint at them. Tablets therefore use the navigation phones use, and the
       sidebar returns at xl where there is room for both. */
    <div className="flex flex-col xl:flex-row h-screen bg-black text-gray-100" style={{ height: '100dvh' }}>
      {/* Mobile Header - Only visible on small screens */}
      <div
        className="relative flex-none xl:hidden bg-gradient-to-r from-gray-900 to-black border-b border-red-900/30"
        style={{ paddingTop: 'env(safe-area-inset-top)' }}
      >
        {/* Brand + settings gear. The gear opens a pill menu of the settings
            pages in place (same pattern as the tab bar's section pills) so
            the user never leaves the current page just to see the options. */}
        <div className="flex items-center justify-between p-3">
          <Link to="/leagues" onClick={cleanupInertAttributes} className="flex items-center space-x-2">
            <img src={getImageUrl(lockupFile)} alt="Sportarr" className="h-8 w-auto" />
            {systemStatus && (
              <span className="text-xs text-gray-400">v{systemStatus.version}</span>
            )}
          </Link>
          <button
            onClick={() => { cleanupInertAttributes(); setSettingsMenuOpen(!settingsMenuOpen); }}
            className={`p-2 rounded-lg transition-colors ${settingsMenuOpen ? 'text-red-500 bg-red-900/20' : 'text-gray-300 hover:text-white hover:bg-red-900/30'}`}
            title="Settings"
          >
            <Cog6ToothIcon className="w-6 h-6" />
          </button>
        </div>

        {/* Settings pill */}
        {settingsMenuOpen && (
          <div className="absolute right-3 top-full z-50 mt-2 w-64 animate-pill-down">
            {/* The menu must end above the tab bar. On a short screen the
                menu scrolls instead. */}
            <div
              className="overflow-y-auto rounded-2xl border border-red-900/40 bg-gradient-to-b from-gray-900 to-black shadow-2xl shadow-black/70"
              style={{ maxHeight: 'calc(100dvh - 10rem - env(safe-area-inset-top) - env(safe-area-inset-bottom))' }}
            >
              {SETTINGS_PAGES.map(({ to, title }) => {
                const current = navPath === to;
                return (
                  <button
                    key={to}
                    onMouseEnter={() => preloadRoute(to)}
                    onClick={() => {
                      setSettingsMenuOpen(false);
                      setNavTarget(to);
                      navigate(to);
                    }}
                    className={`flex w-full items-center justify-between border-b border-gray-800/60 px-5 py-2.5 text-left text-sm font-medium last:border-b-0 ${
                      current ? 'text-red-500' : 'text-gray-200'
                    }`}
                  >
                    {title}
                    {current && <span className="h-1.5 w-1.5 rounded-full bg-red-500" />}
                  </button>
                );
              })}
              {/* Phones and tablets do not show the sidebar. This row is their only Sign Out. */}
              {canSignOut && (
                <button
                  onClick={() => {
                    setSettingsMenuOpen(false);
                    logout();
                  }}
                  className="flex w-full items-center justify-between px-5 py-2.5 text-left text-sm font-medium text-gray-400"
                >
                  Sign Out
                  <ArrowRightOnRectangleIcon className="h-5 w-5" />
                </button>
              )}
            </div>
          </div>
        )}
      </div>

      {/* Backdrop for the settings pill - tap anywhere else to close */}
      {settingsMenuOpen && (
        <div className="fixed inset-0 z-40 xl:hidden" onClick={() => setSettingsMenuOpen(false)} />
      )}

      {/* Sidebar - desktop only. Phones cover every destination via the tab
          bar's pill menus plus the top bar's settings gear; there is no drawer. */}
      <aside className="hidden xl:flex xl:relative inset-y-0 left-0 z-40 w-64 bg-gradient-to-b from-gray-900 to-black border-r border-red-900/30 flex-col">
        {/* Logo - Hidden on mobile (shown in header instead) */}
        <div className="hidden xl:block p-4 border-b border-red-900/30">
          <Link to="/leagues" onClick={cleanupInertAttributes} className="block">
            <img
              src={getImageUrl(lockupFile)}
              alt="Sportarr"
              className="mx-auto h-10 w-auto"
            />
            {systemStatus && (
              <p className="mt-1 text-center text-xs text-gray-400">v{systemStatus.version}</p>
            )}
          </Link>
        </div>

        {/* Navigation */}
        <nav className="flex-1 overflow-y-auto py-4">
          {menuItems.map((item) => (
            <div key={item.label}>
              {item.children ? (
                // Menu with children (expandable and clickable)
                <div>
                  <button
                    onClick={(e) => handleMenuClick(item, e)}
                    onMouseEnter={() => preloadRoute(item.path)}
                    onFocus={() => preloadRoute(item.path)}
                    className="w-full flex items-center justify-between px-4 py-3 text-sm font-medium transition-colors text-gray-300 hover:bg-red-900/10 hover:text-white"
                  >
                    <div className="flex items-center space-x-3">
                      <NavIcon
                      chip
                        icon={item.icon}
                        activeIcon={item.activeIcon}
                        active={item.children.some((child) =>
                          navPath === child.path || navPath.startsWith(`${child.path}/`)
                        )}
                      />
                      <span>{item.label}</span>
                    </div>
                    <ChevronDownIcon
                      className={`w-4 h-4 transition-transform ${
                        expandedMenus.includes(item.label) ? 'rotate-180' : ''
                      }`}
                    />
                  </button>
                  {expandedMenus.includes(item.label) && (
                    <div className="bg-black/30">
                      {item.children.map((child) => (
                        <Link
                          key={child.path}
                          to={child.path}
                          onClick={(e) => { cleanupInertAttributes(); setNavTargetFromClick(e, child.path); }}
                          onMouseEnter={() => preloadRoute(child.path)}
                          onFocus={() => preloadRoute(child.path)}
                          className={`block px-4 py-2.5 pl-12 text-sm transition-colors ${
                            navPath === child.path || navPath.startsWith(`${child.path}/`)
                              ? 'bg-red-900/30 text-white border-l-4 border-red-600'
                              : 'text-gray-400 hover:bg-red-900/10 hover:text-white'
                          }`}
                        >
                          {child.label}
                        </Link>
                      ))}
                    </div>
                  )}
                </div>
              ) : (
                // Single menu item
                <Link
                  to={item.path!}
                  onClick={(e) => { cleanupInertAttributes(); setNavTargetFromClick(e, item.path!); }}
                  onMouseEnter={() => preloadRoute(item.path)}
                  onFocus={() => preloadRoute(item.path)}
                  className={`flex items-center justify-between px-4 py-3 text-sm font-medium transition-colors ${
                    navPath === item.path
                      ? 'bg-red-900/30 text-white border-l-4 border-red-600'
                      : 'text-gray-300 hover:bg-red-900/10 hover:text-white'
                  }`}
                >
                  <div className="flex items-center space-x-3">
                    <NavIcon
                      chip
                      icon={item.icon}
                      activeIcon={item.activeIcon}
                      active={navPath === item.path}
                    />
                    <span>{item.label}</span>
                  </div>
                  {item.badge !== undefined && item.badge > 0 && (
                    <span className="px-2 py-0.5 bg-red-600 text-white text-xs rounded-full min-w-[20px] text-center">
                      {item.badge}
                    </span>
                  )}
                </Link>
              )}
            </div>
          ))}
        </nav>

        {/* Status bar (inside sidebar) */}
        {wideScreen && <FooterStatusBar />}

        {/* Sign Out. It shows when Sportarr holds the session. */}
        {canSignOut && (
          <div className="px-4 py-2 border-t border-red-900/30">
            <button
              onClick={logout}
              className="w-full flex items-center space-x-2 px-3 py-2 text-sm text-gray-400 hover:text-white hover:bg-red-900/20 rounded-lg transition-colors"
            >
              <ArrowRightOnRectangleIcon className="w-5 h-5" />
              <span>Sign Out</span>
            </button>
          </div>
        )}

        {/* Footer */}
        <div className="p-4 border-t border-red-900/30">
          {/* The icons share a row with the first line only. Beside both
              lines, a second icon made the tagline wrap. */}
          <div className="flex items-center justify-between text-xs text-gray-500">
            <p>© 2025{new Date().getFullYear() > 2025 ? `-${new Date().getFullYear()}` : ''} Sportarr</p>
            <div className="flex items-center gap-3">
              <a
                href="https://sportarr.net/donate"
                target="_blank"
                rel="noopener noreferrer"
                className="text-gray-500 hover:text-red-500 transition-colors"
                title="Donate to Sportarr"
                aria-label="Donate to Sportarr"
              >
                <HeartIcon className="w-6 h-6" />
              </a>
              <a
                href="https://discord.gg/YjHVWGWjjG"
                target="_blank"
                rel="noopener noreferrer"
                className="text-gray-500 hover:text-[#5865F2] transition-colors"
                title="Join our Discord server for support"
              >
                <svg width="24" height="24" viewBox="0 0 24 24" fill="currentColor" xmlns="http://www.w3.org/2000/svg" className="w-6 h-6">
                  <path d="M20.317 4.37a19.791 19.791 0 0 0-4.885-1.515a.074.074 0 0 0-.079.037c-.21.375-.444.864-.608 1.25a18.27 18.27 0 0 0-5.487 0a12.64 12.64 0 0 0-.617-1.25a.077.077 0 0 0-.079-.037A19.736 19.736 0 0 0 3.677 4.37a.07.07 0 0 0-.032.027C.533 9.046-.32 13.58.099 18.057a.082.082 0 0 0 .031.057a19.9 19.9 0 0 0 5.993 3.03a.078.078 0 0 0 .084-.028a14.09 14.09 0 0 0 1.226-1.994a.076.076 0 0 0-.041-.106a13.107 13.107 0 0 1-1.872-.892a.077.077 0 0 1-.008-.128a10.2 10.2 0 0 0 .372-.292a.074.074 0 0 1 .077-.01c3.928 1.793 8.18 1.793 12.062 0a.074.074 0 0 1 .078.01c.12.098.246.198.373.292a.077.077 0 0 1-.006.127a12.299 12.299 0 0 1-1.873.892a.077.077 0 0 0-.041.107c.36.698.772 1.362 1.225 1.993a.076.076 0 0 0 .084.028a19.839 19.839 0 0 0 6.002-3.03a.077.077 0 0 0 .032-.054c.5-5.177-.838-9.674-3.549-13.66a.061.061 0 0 0-.031-.03zM8.02 15.33c-1.183 0-2.157-1.085-2.157-2.419c0-1.333.956-2.419 2.157-2.419c1.21 0 2.176 1.096 2.157 2.42c0 1.333-.956 2.418-2.157 2.418zm7.975 0c-1.183 0-2.157-1.085-2.157-2.419c0-1.333.955-2.419 2.157-2.419c1.21 0 2.176 1.096 2.157 2.42c0 1.333-.946 2.418-2.157 2.418z"/>
                </svg>
              </a>
            </div>
          </div>
          <p className="mt-1 text-xs text-gray-500">Universal Sports Event Manager</p>
        </div>
      </aside>

      {/* Main content.
          `scrollbar-gutter: stable` reserves space for the vertical
          scrollbar whether or not it's currently rendered. Without it,
          pages that switch between "fits in viewport" and "overflows"
          (e.g. Add League's chip filter going from Snooker = 1 league
          to Soccer = 628 leagues) caused the scrollbar to appear /
          disappear, the available width to shift by ~15px, and any
          flex-wrap container above the fold to re-pack its chips onto
          different rows. The page-level `html { overflow-y: scroll }`
          in index.css only stabilises the OUTER scrollbar; this
          `<main>` is the actual scroll container for the app shell,
          so the gutter has to be reserved here too. */}
      <main
        className="min-w-0 flex-1 overflow-y-auto [touch-action:pan-y_pinch-zoom] bg-gradient-to-br from-gray-950 via-black to-gray-950 pb-[calc(4.5rem+env(safe-area-inset-bottom))] xl:pb-0"
        style={{ scrollbarGutter: 'stable' }}
      >
        <HealthBanner />
        {/* The shell stays put while a page's chunk loads, so only the
            content area waits. A boundary above the shell would blank the
            sidebar and header too. */}
        <Suspense fallback={<PageFallback />}>
          <Outlet />
        </Suspense>
      </main>

      {/* Phone-only bottom tab bar - covers every destination; no drawer on phones */}
      <MobileTabBar />
      {showOnboarding && (
        <OnboardingWizard
          onClose={() => setShowOnboarding(false)}
          onComplete={() => setShowOnboarding(false)}
          isFirstRunGuide={isFirstRunGuide}
        />
      )}
    </div>
  );
}

/**
 * Persistent warning strip shown on every page while any health check is
 * at Warning (2) or Error (3). Notices stay off the banner - they live on
 * the health page. Polls alongside the page so a failing indexer or
 * download client is visible without opening System > Health.
 */
function HealthBanner() {
  const queryClient = useQueryClient();
  const { data: healthChecks = [] } = useSystemHealth(true);
  const [isDismissing, setIsDismissing] = useState(false);
  const issues = healthChecks.filter((check) => check.level >= 2 && !check.dismissed
    && !(isDismissing && check.level === 2));

  if (issues.length === 0) return null;

  const hasError = issues.some((i) => i.level >= 3);
  // Errors are never dismissible; the X only appears for warning-only banners.
  const dismissable = issues.filter((i) => i.level === 2);

  const dismissAll = async () => {
    if (isDismissing) return;
    setIsDismissing(true);
    try {
      await queryClient.cancelQueries({ queryKey: ['system', 'health'] });
      const previousState = queryClient.getQueryState<SystemHealthCheck[]>(['system', 'health']);
      const previous = previousState?.data;
      const previousUpdatedAt = previousState?.dataUpdatedAt;
      const dismissedTypes = new Set(dismissable.map((issue) => issue.type));
      queryClient.setQueryData<SystemHealthCheck[]>(['system', 'health'], (current) =>
        current?.map((check) => dismissedTypes.has(check.type) && check.level < 3
          ? { ...check, dismissed: true }
          : check), { updatedAt: previousUpdatedAt });
      let failed = false;
      for (const issue of dismissable) {
        try {
          const response = await apiPost('/api/system/health/dismiss', { type: issue.type });
          if (!response.ok) failed = true;
        } catch {
          failed = true;
        }
      }
      if (failed) {
        queryClient.setQueryData(['system', 'health'], previous, { updatedAt: previousUpdatedAt });
        toast.error('Could not dismiss a health warning');
      }
      await queryClient.invalidateQueries({ queryKey: ['system', 'health'] });
    } finally {
      setIsDismissing(false);
    }
  };

  return (
    <div
      className={`flex items-center gap-2 px-4 py-2 text-sm font-medium border-b transition-colors ${
        hasError
          ? 'bg-red-900/40 border-red-700/50 text-red-200'
          : 'bg-yellow-900/30 border-yellow-700/50 text-yellow-200'
      }`}
    >
      <ExclamationCircleIcon className="h-5 w-5 shrink-0" />
      <Link to="/system/health" className="flex-1 min-w-0 truncate hover:underline">
        {issues.length === 1 ? issues[0].message : `${issues.length} health issues detected`}
      </Link>
      <Link to="/system/health" className="shrink-0 underline underline-offset-2">
        Details
      </Link>
      {!hasError && dismissable.length > 0 && (
        <button
          onClick={dismissAll}
          className="shrink-0 ml-1 p-1 rounded hover:bg-black/20 transition-colors"
          title="Dismiss this warning. It stays visible on the Health page, where you can restore it. Dismissals survive restarts; errors always reappear."
        >
          <span className="text-lg leading-none">&times;</span>
        </button>
      )}
    </div>
  );
}
