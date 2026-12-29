import { beforeEach, describe, expect, it, vi } from 'vitest';
import { screen, waitFor } from '@testing-library/react';
import { renderWithProviders, userEvent } from '../../test/test-utils';
import apiClient from '../../api/client';
import OnboardingWizard from '../OnboardingWizard';

vi.mock('../../api/client');
vi.mock('../../contexts/AuthContext', () => ({
  useAuth: () => ({ login: vi.fn() }),
}));

function storedMethod(method: string) {
  vi.mocked(apiClient.get).mockImplementation(async (url: string) => {
    if (url === '/settings') {
      return {
        data: {
          securitySettings: JSON.stringify({ authenticationMethod: method, username: '' }),
          mediaManagementSettings: '{}',
        },
      } as never;
    }
    return { data: [] } as never;
  });
}

describe('the security step of the guide', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(apiClient.put).mockResolvedValue({ data: {} } as never);
  });

  it('leaves single sign-on alone and writes no method', async () => {
    const user = userEvent.setup();
    storedMethod('sso');
    renderWithProviders(<OnboardingWizard onClose={vi.fn()} onComplete={vi.fn()} />);
    await waitFor(() => expect(apiClient.get).toHaveBeenCalledWith('/settings'));

    await user.click(screen.getByRole('button', { name: 'Get started' }));

    expect(screen.getByRole('heading', { name: 'Secure your instance' })).toBeVisible();
    expect(
      await screen.findByText('Sign-in for this Sportarr is set in Settings > General. This guide leaves it as it is.'),
    ).toBeVisible();
    expect(screen.queryByText('No login')).not.toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Next' }));

    expect(screen.queryByRole('heading', { name: 'Secure your instance' })).not.toBeInTheDocument();
    expect(apiClient.put).not.toHaveBeenCalled();
  }, 10000);

  it('writes no method when its first read failed and the stored method is single sign-on', async () => {
    const user = userEvent.setup();
    // The first read of the settings fails. Every later one answers.
    let reads = 0;
    vi.mocked(apiClient.get).mockImplementation(async (url: string) => {
      if (url === '/settings') {
        reads += 1;
        if (reads === 1) throw new Error('The server did not answer.');
        return {
          data: {
            securitySettings: JSON.stringify({ authenticationMethod: 'sso', username: '' }),
            mediaManagementSettings: '{}',
          },
        } as never;
      }
      return { data: [] } as never;
    });
    renderWithProviders(<OnboardingWizard onClose={vi.fn()} onComplete={vi.fn()} />);
    await waitFor(() => expect(apiClient.get).toHaveBeenCalledWith('/settings'));

    await user.click(screen.getByRole('button', { name: 'Get started' }));
    // The guide did not learn the method, so it shows its own choices.
    expect(screen.getByText('No login')).toBeVisible();
    await user.click(screen.getByRole('button', { name: 'Save & Next' }));

    await waitFor(() => expect(reads).toBeGreaterThan(1));
    await waitFor(() => expect(screen.queryByRole('heading', { name: 'Secure your instance' })).not.toBeInTheDocument());
    expect(apiClient.put).not.toHaveBeenCalled();
  }, 10000);

  it('still offers the four methods when the stored method is one of them', async () => {
    const user = userEvent.setup();
    storedMethod('none');
    renderWithProviders(<OnboardingWizard onClose={vi.fn()} onComplete={vi.fn()} />);
    await waitFor(() => expect(apiClient.get).toHaveBeenCalledWith('/settings'));

    await user.click(screen.getByRole('button', { name: 'Get started' }));

    expect(screen.getByText('No login')).toBeVisible();
    expect(screen.getByText('Forms (login page)')).toBeVisible();
    expect(screen.queryByText(/This guide leaves it as it is/)).not.toBeInTheDocument();
  }, 10000);
});
