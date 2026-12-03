import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { Toaster } from 'sonner';
import { renderWithProviders, userEvent } from '../../test/test-utils';
import apiClient from '../../api/client';
import OnboardingWizard from '../OnboardingWizard';

vi.mock('../../api/client');
vi.mock('../../contexts/AuthContext', () => ({
  useAuth: () => ({ login: vi.fn() }),
}));

async function openClientStep() {
  const user = userEvent.setup();
  renderWithProviders(
    <>
      <OnboardingWizard onClose={vi.fn()} onComplete={vi.fn()} />
      <Toaster />
    </>,
  );

  await user.click(screen.getByRole('button', { name: 'Get started' }));
  for (let step = 0; step < 4; step += 1) {
    await user.click(screen.getByRole('button', { name: 'Skip Step' }));
  }

  expect(screen.getByRole('heading', { name: 'Connect your download client' })).toBeVisible();

  return user;
}

describe('onboarding client setup', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(apiClient.get).mockResolvedValue({ data: [] } as never);
    vi.mocked(apiClient.post).mockResolvedValue({ data: { id: 12 } } as never);
  });

  it('sends useSsl when Use SSL is ticked', async () => {
    const user = await openClientStep();

    await user.selectOptions(screen.getByRole('combobox'), '5');
    const host = screen.getByPlaceholderText('localhost');
    await user.clear(host);
    await user.type(host, 'sab.example.com');
    const port = screen.getByRole('spinbutton');
    await user.clear(port);
    await user.type(port, '443');
    await user.click(screen.getByRole('checkbox', { name: 'Use SSL' }));

    await user.click(screen.getByRole('button', { name: 'Test connection' }));

    await waitFor(() => {
      expect(apiClient.post).toHaveBeenCalledWith('/downloadclient/test', expect.objectContaining({
        host: 'sab.example.com', port: 443, useSsl: true,
      }));
    });
  }, 10000);

  it('pasting an https URL ticks SSL and sets the port', async () => {
    const user = await openClientStep();

    fireEvent.change(screen.getByPlaceholderText('localhost'), {
      target: { value: 'https://sab.example.com/' },
    });

    expect(screen.getByPlaceholderText('localhost')).toHaveValue('https://sab.example.com/');
    expect(screen.getByRole('checkbox', { name: 'Use SSL' })).toBeChecked();
    expect(screen.getByRole('spinbutton')).toHaveValue(443);

    await user.click(screen.getByRole('button', { name: 'Test connection' }));

    await waitFor(() => {
      expect(apiClient.post).toHaveBeenCalledWith('/downloadclient/test', expect.objectContaining({
        host: 'sab.example.com', port: 443, useSsl: true,
      }));
    });
  }, 10000);

  it('keeps the port from a pasted URL', async () => {
    await openClientStep();

    fireEvent.change(screen.getByPlaceholderText('localhost'), {
      target: { value: 'https://sab.example.com:8443' },
    });

    expect(screen.getByPlaceholderText('localhost')).toHaveValue('https://sab.example.com:8443');
    expect(screen.getByRole('checkbox', { name: 'Use SSL' })).toBeChecked();
    expect(screen.getByRole('spinbutton')).toHaveValue(8443);
  }, 10000);

  it('edit keeps SSL on a saved client', async () => {
    vi.mocked(apiClient.get).mockImplementation(async (url) => {
      if (url === '/downloadclient') {
        return {
          data: [{
            id: 7,
            name: 'SABnzbd',
            type: 5,
            host: 'sab.example.com',
            port: 443,
            useSsl: true,
            apiKey: '',
          }],
        } as never;
      }
      return { data: [] } as never;
    });
    vi.mocked(apiClient.put).mockResolvedValue({ data: { id: 7 } } as never);

    const user = await openClientStep();

    await user.click(await screen.findByRole('button', { name: 'Edit' }));

    expect(screen.getByRole('checkbox', { name: 'Use SSL' })).toBeChecked();

    await user.click(screen.getByRole('button', { name: 'Update client' }));

    await waitFor(() => {
      expect(apiClient.put).toHaveBeenCalledWith('/downloadclient/7', expect.objectContaining({
        useSsl: true,
      }));
    });
  }, 10000);

  it('keeps the port from a typed URL', async () => {
    const user = await openClientStep();

    const host = screen.getByPlaceholderText('localhost');
    await user.clear(host);
    await user.type(host, 'https://sab.example.com:8443');

    expect(host).toHaveValue('https://sab.example.com:8443');
    expect(screen.getByRole('checkbox', { name: 'Use SSL' })).toBeChecked();
    expect(screen.getByRole('spinbutton')).toHaveValue(8443);
  }, 10000);

  it('saves a fresh client with Use SSL ticked', async () => {
    const user = await openClientStep();

    await user.selectOptions(screen.getByRole('combobox'), '5');
    const host = screen.getByPlaceholderText('localhost');
    await user.clear(host);
    await user.type(host, 'sab.example.com');
    const port = screen.getByRole('spinbutton');
    await user.clear(port);
    await user.type(port, '443');
    await user.click(screen.getByRole('checkbox', { name: 'Use SSL' }));

    await user.click(screen.getByRole('button', { name: '+ Save & add another' }));

    await waitFor(() => {
      expect(apiClient.post).toHaveBeenCalledWith('/downloadclient', expect.objectContaining({
        host: 'sab.example.com', port: 443, useSsl: true,
      }));
    });
  }, 10000);

  it('shows the endpoint message on a failed test', async () => {
    vi.mocked(apiClient.post).mockRejectedValue({
      response: { status: 400, data: { success: false, message: 'Connection refused' } },
    });

    const user = await openClientStep();

    await user.click(screen.getByRole('button', { name: 'Test connection' }));

    expect(await screen.findByText(/Connection refused/)).toBeVisible();
  }, 10000);
});
