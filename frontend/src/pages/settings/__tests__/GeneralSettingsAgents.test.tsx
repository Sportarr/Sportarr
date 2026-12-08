import { beforeEach, describe, expect, it, vi } from 'vitest';
import { screen } from '@testing-library/react';
import { renderWithProviders } from '../../../test/test-utils';
import { apiGet } from '../../../utils/api';
import GeneralSettings from '../GeneralSettings';

vi.mock('../../../utils/api', () => ({
  apiGet: vi.fn(),
  apiPost: vi.fn(),
  apiPut: vi.fn(),
  apiDelete: vi.fn(),
}));

const baseStatus = {
  currentVersion: '4.1.12.1121',
  latestVersion: '4.1.13.1130',
  available: true,
  mechanism: 'builtin',
  automatic: false,
  canInstall: true,
  reason: null,
  releaseUrl: 'https://github.com/Sportarr/Sportarr/releases/tag/v4.1.13.1130',
  installing: false,
};

describe('Media Server Agents', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(apiGet).mockImplementation(async (url: string) => {
      if (url === '/api/update/status') {
        return { ok: true, json: async () => baseStatus } as Response;
      }
      return {
        ok: true,
        json: async () => ({
          updateSettings: JSON.stringify({ branch: 'main', automaticUpdates: false }),
        }),
      } as Response;
    });
  });

  it('footer note covers both plugin sources', async () => {
    renderWithProviders(<GeneralSettings />);

    const note = await screen.findByText(/Plugin downloads come from/);
    expect(note).toHaveTextContent('Sportarr for Plex, Jellyfin, Emby and Kodi');
    expect(note).toHaveTextContent('Silo-Server for Silo');
    expect(screen.getByRole('link', { name: 'Sportarr' })).toHaveAttribute(
      'href',
      'https://github.com/Sportarr/Sportarr/releases/latest',
    );
    expect(screen.getByRole('link', { name: 'Silo-Server' })).toHaveAttribute(
      'href',
      'https://github.com/Silo-Server/silo-plugin-metadata-sportarr/releases/latest',
    );
  });

  it('Silo setup enables the provider right after install', async () => {
    renderWithProviders(<GeneralSettings />);
    const enable = await screen.findByText(/Enable the Sportarr metadata provider/);
    const install = screen.getByText(/install "Sportarr"/);
    expect(install.compareDocumentPosition(enable)).toBe(Node.DOCUMENT_POSITION_FOLLOWING);
  });

  it('places the Silo card after the Kodi card with the API key sentence in its setup', async () => {
    renderWithProviders(<GeneralSettings />);

    const kodi = await screen.findByText('Kodi');
    const silo = await screen.findByText('Silo');
    expect(kodi.compareDocumentPosition(silo)).toBe(Node.DOCUMENT_POSITION_FOLLOWING);

    const enable = await screen.findByText(/Enable the Sportarr metadata provider/);
    expect(enable).toHaveTextContent('API key');
  });

  it('offers the Silo download from Silo-Server releases', async () => {
    renderWithProviders(<GeneralSettings />);

    expect(
      await screen.findByRole('link', { name: 'Download Silo Plugin' }),
    ).toHaveAttribute('href', 'https://github.com/Silo-Server/silo-plugin-metadata-sportarr/releases/latest');
  });
});
