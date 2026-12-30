import { useState } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { apiPost } from '../../utils/api';
import LdapSettings from '../LdapSettings';
import { EMPTY_LDAP_SETTINGS, type LdapSettings as LdapSettingsBlock } from '../../utils/ldap';

vi.mock('../../utils/api', () => ({
  apiPost: vi.fn(),
}));

const DIR = 'ldap://dir.test/dc=example,dc=com#entryuuid';
const JANE = { providerKey: DIR, subject: 'uuid-jane', label: 'jane' };
const BOB = { providerKey: DIR, subject: 'uuid-bob', label: 'bob' };

let latest: LdapSettingsBlock;

function Harness({ initial }: { initial: Partial<LdapSettingsBlock> }) {
  const [value, setValue] = useState<LdapSettingsBlock>({ ...EMPTY_LDAP_SETTINGS, ...initial });
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  latest = value;
  return (
    <LdapSettings
      value={value}
      onChange={setValue}
      certificateValidation="disabledforlocaladdresses"
      username={username}
      password={password}
      onUsernameChange={setUsername}
      onPasswordChange={setPassword}
    />
  );
}

function answer(ok: boolean, body: unknown): Response {
  return { ok, json: async () => body } as Response;
}

describe('ldap settings', () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it('shows the fields with their defaults', () => {
    render(<Harness initial={{}} />);

    expect(screen.getByLabelText('Server address')).toHaveValue('');
    expect(screen.getByLabelText('Port')).toHaveValue(636);
    expect(screen.getByLabelText('Encryption')).toHaveValue('ldaps');
    expect(screen.getByLabelText('Bind DN')).toHaveValue('');
    expect(screen.getByLabelText('Bind password')).toHaveValue('');
    expect(screen.getByLabelText('Base DN')).toHaveValue('');
    expect(screen.getByLabelText('User filter')).toHaveValue('(uid={username})');
    expect(screen.getByLabelText('ID attribute')).toHaveValue('entryUUID');
  });

  it('warns about the plain connection only for none', async () => {
    const user = userEvent.setup();
    render(<Harness initial={{}} />);
    expect(screen.queryByText(/This connection has no encryption/)).not.toBeInTheDocument();

    await user.selectOptions(screen.getByLabelText('Encryption'), 'none');

    expect(
      screen.getByText(
        'This connection has no encryption. The passwords travel as plain text. Use it only for a server on your own network.',
      ),
    ).toBeInTheDocument();

    await user.selectOptions(screen.getByLabelText('Encryption'), 'starttls');

    expect(screen.queryByText(/This connection has no encryption/)).not.toBeInTheDocument();
  });

  it('adds the account of a passed test, keeps the test id and shows the line', async () => {
    const user = userEvent.setup();
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-1', ...JANE }));
    render(<Harness initial={{}} />);

    await user.type(screen.getByLabelText('Username'), 'jane');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Test sign-in' }));

    expect(apiPost).toHaveBeenCalledWith('/api/settings/ldap/test', {
      ldap: expect.objectContaining({ userFilter: '(uid={username})' }),
      certificateValidation: 'disabledforlocaladdresses',
      username: 'jane',
      password: 'secret',
    });
    expect(await screen.findByText('Signed in as jane. Save to keep this.')).toBeInTheDocument();
    expect(latest.testId).toBe('test-1');
    expect(latest.accounts).toEqual([{ ...JANE, unsaved: true }]);
    // The test password is cleared after the answer.
    expect(screen.getByLabelText('Password')).toHaveValue('');
  });

  it('keeps a saved account on the list when the test signs in with it', async () => {
    const user = userEvent.setup();
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-2', ...JANE }));
    render(<Harness initial={{ accounts: [JANE] }} />);

    await user.type(screen.getByLabelText('Username'), 'jane');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Test sign-in' }));

    expect(await screen.findByText('Signed in as jane. Save to keep this.')).toBeInTheDocument();
    expect(latest.accounts).toEqual([{ ...JANE, unsaved: false }]);
  });

  it('leaves the accounts of the old directory when the test proves another one', async () => {
    const user = userEvent.setup();
    const OTHER_DIR = 'ldap://other.test/dc=other,dc=com#entryuuid';
    vi.mocked(apiPost).mockResolvedValue(
      answer(true, { testId: 'test-5', providerKey: OTHER_DIR, subject: 'uuid-bob', label: 'bob' }),
    );
    render(<Harness initial={{ accounts: [JANE] }} />);

    // The person points the section at another directory.
    await user.clear(screen.getByLabelText('Server address'));
    await user.type(screen.getByLabelText('Server address'), 'other.test');
    await user.type(screen.getByLabelText('Username'), 'bob');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Test sign-in' }));

    expect(await screen.findByText('Signed in as bob. Save to keep this.')).toBeInTheDocument();
    // The account of the old directory cannot sign in after a save, and the
    // server refuses a save that names it. It leaves the list at this moment.
    expect(latest.accounts).toEqual([{ providerKey: OTHER_DIR, subject: 'uuid-bob', label: 'bob', unsaved: true }]);
    expect(screen.queryByText('jane')).not.toBeInTheDocument();
  });

  it('keeps the accounts of the directory that the test proves', async () => {
    const user = userEvent.setup();
    // The port is not part of the directory key. The saved account stays.
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-6', ...BOB }));
    render(<Harness initial={{ accounts: [JANE] }} />);

    await user.clear(screen.getByLabelText('Port'));
    await user.type(screen.getByLabelText('Port'), '389');
    await user.type(screen.getByLabelText('Username'), 'bob');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Test sign-in' }));

    expect(await screen.findByText('Signed in as bob. Save to keep this.')).toBeInTheDocument();
    expect(latest.accounts).toEqual([JANE, { ...BOB, unsaved: true }]);
  });

  it('takes an unsaved account of an earlier test away when another test passes', async () => {
    const user = userEvent.setup();
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-7', ...JANE }));
    render(<Harness initial={{}} />);

    await user.type(screen.getByLabelText('Username'), 'jane');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Test sign-in' }));
    expect(await screen.findByText('Signed in as jane. Save to keep this.')).toBeInTheDocument();
    expect(latest.accounts).toEqual([{ ...JANE, unsaved: true }]);

    // A second test with another account. No proven value changed.
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-8', ...BOB }));
    await user.clear(screen.getByLabelText('Username'));
    await user.type(screen.getByLabelText('Username'), 'bob');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Test sign-in' }));
    expect(await screen.findByText('Signed in as bob. Save to keep this.')).toBeInTheDocument();
    // A save takes one tested account, so the account of the earlier test
    // goes, even though the directory is the same one.
    expect(latest.accounts).toEqual([{ ...BOB, unsaved: true }]);

    // The same account tested again keeps its unsaved mark. A change of a
    // proven value must still take it away.
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-10', ...BOB }));
    await user.clear(screen.getByLabelText('Username'));
    await user.type(screen.getByLabelText('Username'), 'bob');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Test sign-in' }));
    expect(await screen.findByText('Signed in as bob. Save to keep this.')).toBeInTheDocument();
    expect(latest.accounts).toEqual([{ ...BOB, unsaved: true }]);
  });

  it('shows the sentence of the server and adds nothing when the test fails', async () => {
    const user = userEvent.setup();
    vi.mocked(apiPost).mockResolvedValue(answer(false, { error: 'The directory server refused the bind DN.' }));
    render(<Harness initial={{}} />);

    await user.type(screen.getByLabelText('Username'), 'jane');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Test sign-in' }));

    expect(await screen.findByText('The directory server refused the bind DN.')).toBeInTheDocument();
    expect(latest.accounts).toEqual([]);
    expect(latest.testId).toBeNull();
    expect(screen.getByLabelText('Password')).toHaveValue('');
  });

  it.each([
    {
      field: 'Server address',
      change: async (user: ReturnType<typeof userEvent.setup>) => {
        await user.type(screen.getByLabelText('Server address'), 'other');
      },
    },
    {
      field: 'Port',
      change: async (user: ReturnType<typeof userEvent.setup>) => {
        await user.type(screen.getByLabelText('Port'), '1');
      },
    },
    {
      field: 'Encryption',
      change: async (user: ReturnType<typeof userEvent.setup>) => {
        await user.selectOptions(screen.getByLabelText('Encryption'), 'starttls');
      },
    },
    {
      field: 'Bind DN',
      change: async (user: ReturnType<typeof userEvent.setup>) => {
        await user.type(screen.getByLabelText('Bind DN'), 'CN=reader,dc=other,dc=com');
      },
    },
    {
      field: 'Bind password',
      change: async (user: ReturnType<typeof userEvent.setup>) => {
        await user.type(screen.getByLabelText('Bind password'), 'new-secret');
      },
    },
    {
      field: 'Base DN',
      change: async (user: ReturnType<typeof userEvent.setup>) => {
        await user.type(screen.getByLabelText('Base DN'), 'dc=other,dc=com');
      },
    },
    {
      field: 'User filter',
      change: async (user: ReturnType<typeof userEvent.setup>) => {
        await user.type(screen.getByLabelText('User filter'), 'x');
      },
    },
    {
      field: 'ID attribute',
      change: async (user: ReturnType<typeof userEvent.setup>) => {
        await user.type(screen.getByLabelText('ID attribute'), 'x');
      },
    },
  ])('takes a passed test away when $field changes', async ({ change }) => {
    const user = userEvent.setup();
    vi.mocked(apiPost).mockResolvedValue(answer(true, { testId: 'test-3', ...BOB }));
    render(<Harness initial={{ accounts: [JANE] }} />);

    await user.type(screen.getByLabelText('Username'), 'bob');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Test sign-in' }));
    expect(await screen.findByText('Signed in as bob. Save to keep this.')).toBeInTheDocument();
    // The saved account stays, and the account of the test is not saved yet.
    expect(latest.accounts).toEqual([JANE, { ...BOB, unsaved: true }]);

    await change(user);

    expect(latest.testId).toBeNull();
    // The account of the test goes. The saved account stays.
    expect(latest.accounts).toEqual([JANE]);
    expect(screen.queryByText('Signed in as bob. Save to keep this.')).not.toBeInTheDocument();
  });

  it('takes no answer of a test that ran before a value change', async () => {
    const user = userEvent.setup();
    let end: (response: Response) => void = () => {};
    vi.mocked(apiPost).mockImplementationOnce(() => new Promise<Response>(resolve => { end = resolve; }));
    render(<Harness initial={{}} />);

    await user.type(screen.getByLabelText('Username'), 'jane');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Test sign-in' }));
    expect(screen.getByRole('button', { name: 'Test sign-in' })).toBeDisabled();

    // The person changes a proven value while the server answers. The
    // password of the test goes with the reset.
    await user.type(screen.getByLabelText('Server address'), 'x');
    expect(screen.getByLabelText('Password')).toHaveValue('');
    end(answer(true, { testId: 'test-4', ...JANE }));
    await new Promise(resolve => setTimeout(resolve, 50));

    expect(latest.testId).toBeNull();
    expect(latest.accounts).toEqual([]);
    expect(screen.queryByText(/Signed in as/)).not.toBeInTheDocument();
  });

  it('removes one account from the list', async () => {
    const user = userEvent.setup();
    render(<Harness initial={{ accounts: [JANE, BOB] }} />);

    await user.click(screen.getByRole('button', { name: 'Remove bob' }));

    expect(latest.accounts).toEqual([JANE]);
    expect(screen.queryByText('bob')).not.toBeInTheDocument();
  });

  it('says that no account is on the list yet', () => {
    render(<Harness initial={{}} />);

    expect(screen.getByText('None yet. A test sign-in adds the account that signed in.')).toBeInTheDocument();
  });

  it('gives the test area its own heading and one help line', () => {
    render(<Harness initial={{}} />);

    // The heading is a paragraph, in the style of the other labels.
    expect(screen.getByText('Test sign-in', { selector: 'p' })).toBeInTheDocument();
    expect(
      screen.getByText(
        'Enter the username and the password of a directory account. A passed test puts that account on the list. The test does not store the password.',
      ),
    ).toBeInTheDocument();
    expect(screen.queryByText('The username of a directory account.')).not.toBeInTheDocument();
    expect(screen.queryByText('Its password. The test does not store it.')).not.toBeInTheDocument();
  });

  it('shows the two fields of the second way in only with the box on', async () => {
    const user = userEvent.setup();
    render(<Harness initial={{}} />);

    // The test area holds the username and the password of the test. The
    // local fields belong to the second way in.
    expect(screen.getByLabelText('Username')).toBeInTheDocument();
    expect(screen.queryByLabelText('Local username')).not.toBeInTheDocument();
    expect(screen.queryByLabelText('Local password')).not.toBeInTheDocument();

    await user.click(screen.getByRole('checkbox', { name: 'Also allow the local username and password' }));

    expect(latest.allowPassword).toBe(true);
    expect(screen.getByLabelText('Local username')).toBeInTheDocument();
    expect(screen.getByLabelText('Local password')).toBeInTheDocument();
  });

  it('shows the help line about the password only while passwordSet is false', async () => {
    const user = userEvent.setup();
    render(<Harness initial={{ passwordSet: false }} />);

    await user.click(screen.getByRole('checkbox', { name: 'Also allow the local username and password' }));

    expect(screen.getByLabelText('Local password')).toHaveAttribute('placeholder', 'At least 6 characters');
    expect(
      screen.getByText('Enter a username and a password. A password that was set before does not carry over.'),
    ).toBeInTheDocument();
  });

  it('keeps the help line about the password away when the password is set', async () => {
    const user = userEvent.setup();
    render(<Harness initial={{ passwordSet: true }} />);

    await user.click(screen.getByRole('checkbox', { name: 'Also allow the local username and password' }));

    expect(screen.getByLabelText('Local password')).toHaveAttribute(
      'placeholder',
      'Leave blank to keep the current password',
    );
    expect(screen.queryByText(/does not carry over/)).not.toBeInTheDocument();
  });

  it('takes no answer of a test after the section went away', async () => {
    const user = userEvent.setup();
    let end: (response: Response) => void = () => {};
    vi.mocked(apiPost).mockImplementationOnce(() => new Promise<Response>(resolve => { end = resolve; }));
    const onChange = vi.fn();
    const { unmount } = render(
      <LdapSettings
        value={{ ...EMPTY_LDAP_SETTINGS }}
        onChange={onChange}
        certificateValidation="enabled"
        username=""
        password=""
        onUsernameChange={() => {}}
        onPasswordChange={() => {}}
      />,
    );
    await user.type(screen.getByLabelText('Username'), 'jane');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Test sign-in' }));

    // Another method is chosen, and the page takes the section away.
    unmount();
    end(answer(true, { testId: 'test-9', ...JANE }));
    await new Promise(resolve => setTimeout(resolve, 50));

    expect(onChange).not.toHaveBeenCalled();
  });
});