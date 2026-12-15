import type { ConfigurationViewModel } from './api/types.gen';

export function hasBehavioralTracker(configuration: ConfigurationViewModel) {
    return configuration.integrationClients.some(client => client.name === 'Behavioral tracker');
}

export function getViewStatus(trackViews: boolean, configuration: ConfigurationViewModel) {
    if (!trackViews) return { color: 'default', label: 'Not configured' };
    if (!configuration.contentMiddlewareEnabled) return { color: 'warning', label: 'Middleware missing' };
    if (!hasBehavioralTracker(configuration)) return { color: 'warning', label: 'Tracker missing' };
    return { color: 'positive', label: 'Enabled' };
}
