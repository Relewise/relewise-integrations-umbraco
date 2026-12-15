import assert from 'node:assert/strict';
import test from 'node:test';
import { getViewStatus } from '../src/view-status.ts';

const integrationOnly = {
    contentMiddlewareEnabled: true,
    integrationClients: [{ name: 'Tracker' }, { name: 'Searcher' }, { name: 'Data accessor' }]
};

test('an integration tracker alone cannot deliver views', () => {
    assert.deepEqual(getViewStatus(true, integrationOnly), { color: 'warning', label: 'Tracker missing' });
});

test('missing middleware takes priority over a missing tracker', () => {
    const configuration = { ...integrationOnly, contentMiddlewareEnabled: false };
    assert.deepEqual(getViewStatus(true, configuration), { color: 'warning', label: 'Middleware missing' });
});

test('a mapping without view tracking needs neither middleware nor a tracker', () => {
    const configuration = { ...integrationOnly, contentMiddlewareEnabled: false };
    assert.deepEqual(getViewStatus(false, configuration), { color: 'default', label: 'Not configured' });
});

test('tracking is enabled when the middleware and behavioral tracker are available', () => {
    const configuration = {
        ...integrationOnly,
        integrationClients: [...integrationOnly.integrationClients, { name: 'Behavioral tracker' }]
    };
    assert.deepEqual(getViewStatus(true, configuration), { color: 'positive', label: 'Enabled' });
});
