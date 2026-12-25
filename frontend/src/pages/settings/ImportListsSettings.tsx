import { useState, useEffect } from 'react';
import { PlusIcon, PencilIcon, TrashIcon, XMarkIcon, ArrowPathIcon } from '@heroicons/react/24/outline';
import { apiGet, apiPost, apiPut, apiDelete } from '../../utils/api';
import SettingsHeader from '../../components/SettingsHeader';

interface ImportList {
  id?: number;
  name: string;
  enabled: boolean;
  listType: number;
  url: string;
  apiKey?: string;
  qualityProfileId: number;
  rootFolderPath: string;
  monitorEvents: boolean;
  searchOnAdd: boolean;
  tags: number[];
  minimumDaysBeforeEvent: number;
  leagueFilter?: string;
  lastSync?: string;
  lastSyncMessage?: string;
}

interface QualityProfile {
  id: number;
  name: string;
}

interface RootFolder {
  id: number;
  path: string;
}

interface Tag {
  id: number;
  label: string;
}

// Values mirror the backend ImportListType enum exactly (Sportarr.Data/Models/ImportList.cs).
// Previously several of these were off by one or two ordinals (a dropdown-vs-enum
// alignment bug), so picking "Custom API" silently persisted UFCSchedule and picking
// "Custom Script" silently persisted BellatorSchedule - see the fixed FINDINGS.md entry
// for the incident. CustomScript (5) is intentionally omitted here: it has zero sync
// implementation on the backend (a pure stub that always finds nothing), and shipping a
// selectable option with no working behavior behind it misleads the user. A list
// type only appears in the dropdown once it actually syncs something.
const IMPORT_LIST_TYPES = [
  { value: 0, label: 'RSS Feed', description: 'RSS/Atom feed with event listings' },
  { value: 1, label: 'Custom API', description: 'JSON API endpoint returning event data (Tapology, Sherdog, etc.)' },
  { value: 2, label: 'Calendar/iCal', description: 'iCalendar (.ics) feed with event schedules' },
  { value: 3, label: 'UFC Schedule', description: 'UFC schedule feed (iCal/RSS) - same sync engine as Calendar/iCal, labeled separately for clarity when managing multiple sport feeds' },
  { value: 4, label: 'Bellator Schedule', description: 'Bellator schedule feed (iCal/RSS) - same sync engine as Calendar/iCal, labeled separately for clarity when managing multiple sport feeds' },
  { value: 6, label: 'Sportarr List', description: 'A sportarr.net list URL - adds and monitors the leagues (and teams) it references' },
];
const CUSTOM_API = 1;
const SPORTARR_LIST = 6;

export default function ImportListsSettings() {
  const [showAdvanced, setShowAdvanced] = useState(
    () => localStorage.getItem('sportarr-showAdvanced-importlists') === 'true'
  );
  const [importLists, setImportLists] = useState<ImportList[]>([]);
  const [qualityProfiles, setQualityProfiles] = useState<QualityProfile[]>([]);
  const [rootFolders, setRootFolders] = useState<RootFolder[]>([]);
  const [tags, setTags] = useState<Tag[]>([]);
  const [loading, setLoading] = useState(true);
  const [editingList, setEditingList] = useState<ImportList | null>(null);
  const [showAddModal, setShowAddModal] = useState(false);
  const [showDeleteConfirm, setShowDeleteConfirm] = useState<number | null>(null);
  const [syncingId, setSyncingId] = useState<number | null>(null);
  const [savingList, setSavingList] = useState(false);
  const [syncMessage, setSyncMessage] = useState<string | null>(null);

  const [formData, setFormData] = useState<ImportList>({
    name: '',
    enabled: true,
    listType: 0,
    url: '',
    qualityProfileId: 1,
    rootFolderPath: '',
    monitorEvents: true,
    searchOnAdd: false,
    tags: [],
    minimumDaysBeforeEvent: 0,
  });

  useEffect(() => {
    loadData();
  }, []);

  useEffect(() => {
    localStorage.setItem('sportarr-showAdvanced-importlists', showAdvanced.toString());
  }, [showAdvanced]);

  const loadData = async () => {
    try {
      const [listsRes, profilesRes, foldersRes, tagsRes] = await Promise.all([
        apiGet('/api/importlist'),
        apiGet('/api/qualityprofile'),
        apiGet('/api/rootfolder'),
        apiGet('/api/tag'),
      ]);
      setImportLists(listsRes.ok ? await listsRes.json() : []);
      setQualityProfiles(profilesRes.ok ? await profilesRes.json() : []);
      setRootFolders(foldersRes.ok ? await foldersRes.json() : []);
      setTags(tagsRes.ok ? await tagsRes.json() : []);
    } catch (error) {
      console.error('Failed to load data:', error);
    } finally {
      setLoading(false);
    }
  };

  const handleSave = async () => {
    // One save at a time. A second click before the first answered created the
    // list twice, and both copies then synced immediately and went on polling
    // the same upstream source for ever, duplicating searches and grabs with
    // them when search on add was set.
    if (savingList) return;
    setSavingList(true);
    try {
      const url = editingList ? `/api/importlist/${editingList.id}` : '/api/importlist';
      // Only a Custom API list uses the key. A key typed for that type must
      // not be stored with a list of another type.
      const list = { ...formData, apiKey: formData.listType === CUSTOM_API ? formData.apiKey : undefined };
      const response = editingList
        ? await apiPut(url, list)
        : await apiPost(url, list);

      if (response.ok) {
        // On create, the backend now syncs immediately (rather than
        // waiting up to 6 hours for the background pass) and returns the
        // list with lastSyncMessage already populated - surface it right
        // away instead of leaving the user to guess whether anything
        // happened.
        if (!editingList) {
          const created = await response.json();
          if (created.lastSyncMessage) setSyncMessage(created.lastSyncMessage);
        }
        await loadData();
        setShowAddModal(false);
        setEditingList(null);
        resetForm();
      }
    } catch (error) {
      console.error('Error saving import list:', error);
    } finally {
      setSavingList(false);
    }
  };

  const handleDelete = async (id: number) => {
    try {
      const response = await apiDelete(`/api/importlist/${id}`);
      if (response.ok) {
        await loadData();
        setShowDeleteConfirm(null);
      }
    } catch (error) {
      console.error('Error deleting import list:', error);
    }
  };

  const handleSync = async (id: number) => {
    setSyncingId(id);
    setSyncMessage(null);
    try {
      const response = await apiPost(`/api/importlist/${id}/sync`, {});
      const result = await response.json().catch(() => null);
      if (result?.message) setSyncMessage(result.message);
      if (response.ok) {
        await loadData();
      }
    } catch (error) {
      console.error('Error syncing import list:', error);
    } finally {
      setSyncingId(null);
    }
  };

  const openAddModal = () => {
    setEditingList(null);
    resetForm();
    setShowAddModal(true);
  };

  const openEditModal = (list: ImportList) => {
    setEditingList(list);
    setFormData({ ...list });
    setShowAddModal(true);
  };

  const resetForm = () => {
    setFormData({
      name: '',
      enabled: true,
      listType: 0,
      url: '',
      qualityProfileId: qualityProfiles[0]?.id || 1,
      rootFolderPath: rootFolders[0]?.path || '',
      monitorEvents: true,
      searchOnAdd: false,
      tags: [],
      minimumDaysBeforeEvent: 0,
    });
  };

  const toggleTag = (tagId: number) => {
    setFormData(prev => ({
      ...prev,
      tags: prev.tags.includes(tagId)
        ? prev.tags.filter(t => t !== tagId)
        : [...prev.tags, tagId]
    }));
  };

  const getListTypeName = (type: number) => {
    return IMPORT_LIST_TYPES.find(t => t.value === type)?.label || 'Unknown';
  };

  if (loading) {
    return (
      <div className="max-w-6xl mx-auto text-center py-12">
        <div className="text-gray-400">Loading import lists...</div>
      </div>
    );
  }

  return (
    <div>
      <SettingsHeader
        title="Import Lists"
        subtitle="Automatically discover and add events from external sources"
        showSaveButton={false}
      >
        <label className="flex items-center space-x-2 cursor-pointer text-sm text-gray-300">
          <input
            type="checkbox"
            checked={showAdvanced}
            onChange={(e) => setShowAdvanced(e.target.checked)}
            className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600 focus:ring-offset-gray-900"
          />
          <span>Show Advanced</span>
        </label>
      </SettingsHeader>

      <div className="max-w-6xl mx-auto px-6">

      {syncMessage && (
        <div className="mb-4 flex items-start justify-between gap-3 rounded-lg border border-blue-900/30 bg-blue-900/10 px-4 py-3 text-sm text-blue-300">
          <span>{syncMessage}</span>
          <button onClick={() => setSyncMessage(null)} className="flex-shrink-0 text-blue-400 hover:text-white">
            <XMarkIcon className="w-4 h-4" />
          </button>
        </div>
      )}

      {/* Import Lists Table */}
      <div className="bg-gradient-to-br from-gray-900 to-black border border-red-900/30 rounded-lg p-6">
        <div className="flex items-center justify-between mb-6">
          <h3 className="text-xl font-semibold text-white">Import Lists</h3>
          <button
            onClick={openAddModal}
            className="flex items-center px-4 py-2 bg-red-600 hover:bg-red-700 text-white rounded-lg transition-colors"
          >
            <PlusIcon className="w-4 h-4 mr-2" />
            Add Import List
          </button>
        </div>

        {importLists.length === 0 ? (
          <div className="text-center py-12">
            <p className="text-gray-500 mb-4">No import lists configured</p>
            <p className="text-sm text-gray-600">
              Add an import list to automatically discover events from external sources
            </p>
          </div>
        ) : (
          <div className="overflow-x-auto">
            <table className="w-full">
              <thead>
                <tr className="border-b border-gray-800">
                  <th className="text-left py-3 px-4 text-gray-400 font-medium">Name</th>
                  <th className="text-left py-3 px-4 text-gray-400 font-medium">Type</th>
                  <th className="text-left py-3 px-4 text-gray-400 font-medium">Status</th>
                  <th className="text-left py-3 px-4 text-gray-400 font-medium">Last Sync</th>
                  <th className="text-right py-3 px-4 text-gray-400 font-medium">Actions</th>
                </tr>
              </thead>
              <tbody>
                {importLists.map((list) => (
                  <tr key={list.id} className="border-b border-gray-800 hover:bg-gray-900/50 transition-colors">
                    <td className="py-3 px-4">
                      <div className="flex items-center">
                        <span className="text-white font-medium">{list.name}</span>
                        {!list.enabled && (
                          <span className="ml-2 px-2 py-0.5 bg-gray-700 text-gray-400 text-xs rounded">
                            Disabled
                          </span>
                        )}
                      </div>
                    </td>
                    <td className="py-3 px-4 text-gray-300">{getListTypeName(list.listType)}</td>
                    <td className="py-3 px-4">
                      {list.enabled ? (
                        <span className="px-2 py-1 bg-green-900/30 text-green-400 text-xs rounded">
                          Enabled
                        </span>
                      ) : (
                        <span className="px-2 py-1 bg-gray-700 text-gray-400 text-xs rounded">
                          Disabled
                        </span>
                      )}
                    </td>
                    <td className="py-3 px-4 text-sm text-gray-400">
                      {list.lastSync ? new Date(list.lastSync).toLocaleDateString() : 'Never'}
                      {list.lastSyncMessage && (
                        <p className="mt-0.5 max-w-xs truncate text-xs text-gray-500" title={list.lastSyncMessage}>
                          {list.lastSyncMessage}
                        </p>
                      )}
                    </td>
                    <td className="py-3 px-4">
                      <div className="flex items-center justify-end space-x-2">
                        <button
                          onClick={() => handleSync(list.id!)}
                          disabled={syncingId === list.id}
                          className="p-2 text-gray-400 hover:text-white hover:bg-gray-800 rounded transition-colors disabled:opacity-50"
                          title="Sync Now"
                        >
                          <ArrowPathIcon className={`w-5 h-5 ${syncingId === list.id ? 'animate-spin' : ''}`} />
                        </button>
                        <button
                          onClick={() => openEditModal(list)}
                          className="p-2 text-gray-400 hover:text-white hover:bg-gray-800 rounded transition-colors"
                          title="Edit"
                        >
                          <PencilIcon className="w-5 h-5" />
                        </button>
                        <button
                          onClick={() => setShowDeleteConfirm(list.id!)}
                          className="p-2 text-gray-400 hover:text-red-400 hover:bg-red-950/30 rounded transition-colors"
                          title="Delete"
                        >
                          <TrashIcon className="w-5 h-5" />
                        </button>
                      </div>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </div>

      {/* Add/Edit Modal */}
      {showAddModal && (
        <div className="fixed inset-0 bg-black/80 backdrop-blur-sm z-50 flex items-center justify-center p-4 overflow-y-auto">
          <div className="bg-gradient-to-br from-gray-900 to-black border border-red-900/50 rounded-lg p-6 max-w-2xl w-full my-8">
            <div className="flex items-center justify-between mb-6">
              <h3 className="text-2xl font-bold text-white">
                {editingList ? 'Edit Import List' : 'Add Import List'}
              </h3>
              <button
                onClick={() => {
                  setShowAddModal(false);
                  setEditingList(null);
                }}
                className="p-2 text-gray-400 hover:text-white hover:bg-gray-800 rounded transition-colors"
              >
                <XMarkIcon className="w-6 h-6" />
              </button>
            </div>

            <div className="space-y-6 max-h-[70vh] overflow-y-auto pr-2">
              {/* Name */}
              <div>
                <label className="block text-sm font-medium text-gray-300 mb-2">Name *</label>
                <input
                  type="text"
                  value={formData.name}
                  onChange={(e) => setFormData({ ...formData, name: e.target.value })}
                  className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                  placeholder="e.g., Motorsport Schedule, Football Events"
                />
              </div>

              {/* List Type */}
              <div>
                <label className="block text-sm font-medium text-gray-300 mb-2">List Type *</label>
                <select
                  value={formData.listType}
                  onChange={(e) => setFormData({ ...formData, listType: parseInt(e.target.value) })}
                  className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                >
                  {IMPORT_LIST_TYPES.map(type => (
                    <option key={type.value} value={type.value}>
                      {type.label} - {type.description}
                    </option>
                  ))}
                </select>
              </div>

              {/* URL */}
              <div>
                <label className="block text-sm font-medium text-gray-300 mb-2">URL *</label>
                <input
                  type="text"
                  value={formData.url}
                  onChange={(e) => setFormData({ ...formData, url: e.target.value })}
                  className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600 font-mono text-sm"
                  placeholder="https://example.com/events.rss"
                />
              </div>

              {/* Only a Custom API list sends the key. */}
              {showAdvanced && formData.listType === CUSTOM_API && (
                <div>
                  <label className="block text-sm font-medium text-gray-300 mb-2">API Key (Optional)</label>
                  <input
                    type="password"
                    autoComplete="new-password"
                    value={formData.apiKey || ''}
                    onChange={(e) => setFormData({ ...formData, apiKey: e.target.value })}
                    className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600 font-mono text-sm"
                    placeholder="API key if required"
                  />
                </div>
              )}

              {/* Quality Profile */}
              <div>
                <label className="block text-sm font-medium text-gray-300 mb-2">Quality Profile *</label>
                <select
                  value={formData.qualityProfileId}
                  onChange={(e) => setFormData({ ...formData, qualityProfileId: parseInt(e.target.value) })}
                  className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                >
                  {qualityProfiles.map(profile => (
                    <option key={profile.id} value={profile.id}>{profile.name}</option>
                  ))}
                </select>
              </div>

              {/* Root Folder */}
              <div>
                <label className="block text-sm font-medium text-gray-300 mb-2">Root Folder *</label>
                <select
                  value={formData.rootFolderPath}
                  onChange={(e) => setFormData({ ...formData, rootFolderPath: e.target.value })}
                  className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                >
                  {rootFolders.map(folder => (
                    <option key={folder.id} value={folder.path}>{folder.path}</option>
                  ))}
                </select>
              </div>

              {/* Checkboxes */}
              <div className="space-y-3">
                <label className="flex items-center space-x-3 cursor-pointer">
                  <input
                    type="checkbox"
                    checked={formData.enabled}
                    onChange={(e) => setFormData({ ...formData, enabled: e.target.checked })}
                    className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                  />
                  <span className="text-sm font-medium text-gray-300">Enable this import list</span>
                </label>

                <label className="flex items-center space-x-3 cursor-pointer">
                  <input
                    type="checkbox"
                    checked={formData.monitorEvents}
                    onChange={(e) => setFormData({ ...formData, monitorEvents: e.target.checked })}
                    className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                  />
                  <span className="text-sm font-medium text-gray-300">Monitor discovered events</span>
                </label>

                <label className="flex items-center space-x-3 cursor-pointer">
                  <input
                    type="checkbox"
                    checked={formData.searchOnAdd}
                    onChange={(e) => setFormData({ ...formData, searchOnAdd: e.target.checked })}
                    className="w-4 h-4 rounded border-gray-600 bg-gray-800 text-red-600 focus:ring-red-600"
                  />
                  <span className="text-sm font-medium text-gray-300">Search for events on add</span>
                </label>
              </div>

              {/* A Sportarr List adds leagues. It does not use these two filters. */}
              {showAdvanced && formData.listType !== SPORTARR_LIST && (
                <>
                  <div>
                    <label className="block text-sm font-medium text-gray-300 mb-2">
                      Minimum Days Before Event
                    </label>
                    <input
                      type="number"
                      min="0"
                      value={formData.minimumDaysBeforeEvent}
                      onChange={(e) => setFormData({ ...formData, minimumDaysBeforeEvent: parseInt(e.target.value) || 0 })}
                      className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                    />
                    <p className="text-xs text-gray-500 mt-1">
                      Only add events at least this many days in the future (0 = all future events)
                    </p>
                  </div>

                  <div>
                    <label className="block text-sm font-medium text-gray-300 mb-2">
                      League/Organization Filter (Optional)
                    </label>
                    <input
                      type="text"
                      value={formData.leagueFilter || ''}
                      onChange={(e) => setFormData({ ...formData, leagueFilter: e.target.value })}
                      className="w-full px-4 py-2 bg-gray-800 border border-gray-700 rounded-lg text-white focus:outline-none focus:border-red-600"
                      placeholder="e.g., UFC, PFL"
                    />
                    <p className="text-xs text-gray-500 mt-1">
                      Comma-separated leagues or organizations to filter (empty = all)
                    </p>
                  </div>
                </>
              )}

              {/* Tags */}
              <div>
                <label className="block text-sm font-medium text-gray-300 mb-2">Tags (Optional)</label>
                <div className="flex flex-wrap gap-2">
                  {tags.map((tag) => (
                    <button
                      key={tag.id}
                      onClick={() => toggleTag(tag.id)}
                      className={`px-3 py-1 rounded text-sm transition-colors ${
                        formData.tags.includes(tag.id)
                          ? 'bg-red-600 text-white'
                          : 'bg-gray-800 text-gray-400 hover:bg-gray-700'
                      }`}
                    >
                      {tag.label}
                    </button>
                  ))}
                  {tags.length === 0 && (
                    <p className="text-sm text-gray-500">No tags available</p>
                  )}
                </div>
              </div>
            </div>

            <div className="mt-6 pt-6 border-t border-gray-800 flex items-center justify-end space-x-3">
              <button
                onClick={() => {
                  setShowAddModal(false);
                  setEditingList(null);
                }}
                className="px-4 py-2 bg-gray-800 hover:bg-gray-700 text-white rounded-lg transition-colors"
              >
                Cancel
              </button>
              <button
                onClick={handleSave}
                disabled={!formData.name || !formData.url || savingList}
                className="px-4 py-2 bg-red-600 hover:bg-red-700 disabled:opacity-50 disabled:cursor-not-allowed text-white rounded-lg transition-colors"
              >
                Save
              </button>
            </div>
          </div>
        </div>
      )}

      {/* Delete Confirmation */}
      {showDeleteConfirm !== null && (
        <div className="fixed inset-0 bg-black/80 backdrop-blur-sm z-50 flex items-center justify-center p-4">
          <div className="bg-gradient-to-br from-gray-900 to-black border border-red-900/50 rounded-lg p-6 max-w-md w-full">
            <h3 className="text-2xl font-bold text-white mb-4">Delete Import List?</h3>
            <p className="text-gray-400 mb-6">
              Are you sure you want to delete this import list? This action cannot be undone.
            </p>
            <div className="flex items-center justify-end space-x-3">
              <button
                onClick={() => setShowDeleteConfirm(null)}
                className="px-4 py-2 bg-gray-800 hover:bg-gray-700 text-white rounded-lg transition-colors"
              >
                Cancel
              </button>
              <button
                onClick={() => handleDelete(showDeleteConfirm)}
                className="px-4 py-2 bg-red-600 hover:bg-red-700 text-white rounded-lg transition-colors"
              >
                Delete
              </button>
            </div>
          </div>
        </div>
      )}
      </div>
    </div>
  );
}
