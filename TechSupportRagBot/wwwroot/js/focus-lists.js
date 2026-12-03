(() => {
    const t = key => window.ceText?.[key] || key;
    function createElement(tag, className, text) {
        const element = document.createElement(tag);
        element.className = className;
        if (text != null) element.textContent = text;
        return element;
    }

    function setupWorkspace(list, title) {
        const workspace = createElement('div', 'focus-list-workspace');
        const nav = createElement('nav', 'focus-list-nav');
        nav.setAttribute('aria-label', title);
        const heading = createElement('div', 'focus-list-nav-heading', title);
        nav.append(heading);
        list.before(workspace);
        workspace.append(nav, list);
        list.classList.add('focus-list-pane');
        list.setAttribute('tabindex', '0');
        return { workspace, nav, heading };
    }

    function addButton(nav, label, count, selected) {
        const button = createElement('button', 'focus-list-button', null);
        button.type = 'button';
        button.dataset.groupChoice = '';
        button.append(createElement('span', 'focus-list-button-label', label));
        if (count != null) button.append(createElement('span', 'focus-list-count', count));
        button.setAttribute('aria-current', selected ? 'true' : 'false');
        nav.append(button);
        return button;
    }

    function addPaneHeading(pane, overline, title, count, subtitle) {
        const heading = createElement('div', 'focus-list-pane-heading');
        const main = createElement('div', 'focus-list-pane-heading-main');
        main.append(createElement('span', 'focus-list-overline', overline));
        main.append(createElement('h3', '', title));
        if (subtitle) main.append(createElement('small', 'focus-list-pane-subtitle', subtitle));
        heading.append(main);
        if (count != null) heading.append(createElement('span', 'focus-list-pane-count', count));
        pane.prepend(heading);
        return heading;
    }

    function makeSelector(nav, pane, items) {
        let active = 0;
        const select = (index) => {
            active = index;
            items.forEach((item, itemIndex) => {
                item.button.setAttribute('aria-current', String(index === itemIndex));
                item.show(false);
            });
            items[index].show(true);
            pane.scrollTop = 0;
        };
        items.forEach((item, index) => item.button.addEventListener('click', () => select(index)));
        if (items.length) select(active);
        setupGroupFilter(nav);
    }

    function setupGroupFilter(nav) {
        if (nav.classList.contains('group-filter-ready')) return;
        const choices = [...nav.querySelectorAll('[data-group-choice]')];
        if (!choices.length || (choices.length < 9 && nav.dataset.groupFilter !== 'always')) return;
        const input = createElement('input', 'group-filter-input');
        const label = nav.dataset.filterLabel || t('FilterGroups');
        input.type = 'search';
        input.placeholder = label;
        input.setAttribute('aria-label', label);
        const empty = createElement('p', 'group-filter-empty', nav.dataset.filterEmpty || t('NoMatchingGroups'));
        empty.setAttribute('role', 'status');
        empty.hidden = true;
        const list = createElement('div', 'group-filter-choices');
        const first = nav.querySelector(':scope > .focus-list-nav-group, :scope > [data-group-choice], :scope > [data-group-container]');
        first.before(input, list, empty);
        const entries = [];
        let group = null;
        const containers = new Map();
        let filtering = false;
        for (const item of [...nav.children]) {
            if (item.matches('[data-group-container]')) {
                containers.set(item, [...item.querySelectorAll('[data-group-choice]')]);
            } else if (item.matches('.focus-list-nav-group')) {
                group = { label: item, choices: [] };
                entries.push(group);
            } else if (!item.matches('[data-group-choice]')) {
                continue;
            } else {
                group?.choices.push(item);
            }
            list.append(item);
        }
        input.addEventListener('input', () => {
            const terms = input.value.trim().toLocaleLowerCase().split(/\s+/).filter(Boolean);
            if (!filtering && terms.length) {
                for (const container of containers.keys()) container.dataset.openBeforeSearch = String(container.open);
            }
            filtering = terms.length > 0;
            let count = 0;
            for (const choice of choices) {
                const value = (choice.dataset.groupSearch || choice.textContent).toLocaleLowerCase();
                choice.hidden = !terms.every(term => value.includes(term));
                if (!choice.hidden) count++;
            }
            for (const entry of entries) entry.label.hidden = entry.choices.every(choice => choice.hidden);
            for (const [container, links] of containers) {
                container.hidden = links.every(link => link.hidden);
                if (filtering) container.open = !container.hidden;
                else container.open = container.dataset.openBeforeSearch === 'true';
            }
            empty.hidden = count > 0;
            list.scrollTop = 0;
        });
        nav.classList.add('group-filter-ready');
        const current = list.querySelector('[aria-current="page"], [aria-current="true"]');
        if (current) {
            list.scrollTop += current.getBoundingClientRect().top - list.getBoundingClientRect().top
                - (list.clientHeight - current.offsetHeight) / 2;
        }
    }

    function setupClientTickets() {
        const list = document.querySelector('.ticket-group-list');
        if (!list || !list.querySelector('.client-ticket-machine-group')) return;
        const groups = [...list.querySelectorAll(':scope > .client-ticket-machine-group')];
        const { nav } = setupWorkspace(list, t('Equipment'));
        list.classList.add('focus-client-list');
        const items = groups.map(group => {
            const name = group.querySelector('.machine-summary h2')?.textContent.trim() || t('Equipment');
            const serial = group.dataset.serial?.trim();
            const count = group.querySelectorAll('.ticket-card').length;
            const button = addButton(nav, serial ? `${name} · № ${serial}` : name, String(count), false);
            group.open = true;
            return {
                button,
                show(selected) {
                    group.hidden = !selected;
                    if (selected) {
                        list.querySelector('.focus-list-pane-heading')?.remove();
                        addPaneHeading(list, t('Equipment'), name, `${count} ${t('TicketsGenitive')}`, serial ? `${t('SerialNumber')}: ${serial}` : null);
                    }
                }
            };
        });
        makeSelector(nav, list, items);
    }

    function setupDashboard() {
        document.querySelectorAll('.dashboard-machine-list').forEach(list => {
            const groups = [...list.querySelectorAll(':scope > .dashboard-machine-group')];
            if (!groups.length) return;
            const { nav } = setupWorkspace(list, t('Equipment'));
            list.classList.add('focus-dashboard-list');
            const items = groups.map(group => {
                const name = group.querySelector('.dashboard-machine-title strong')?.textContent.trim() || t('Equipment');
                const serial = group.dataset.serial?.trim();
                const count = group.querySelectorAll('.focus-dashboard-record').length;
                const button = addButton(nav, serial ? `${name} · № ${serial}` : name, String(count), false);
                group.open = true;
                return {
                    button,
                    show(selected) {
                        group.hidden = !selected;
                        if (selected) {
                            list.querySelector('.focus-list-pane-heading')?.remove();
                            addPaneHeading(list, t('Tickets'), name, `${count}`, serial ? `${t('SerialNumber')}: ${serial}` : null);
                        }
                    }
                };
            });
            makeSelector(nav, list, items);
        });
    }

    function setupIndexedChats() {
        const list = document.querySelector('.indexed-chat-list');
        if (!list) return;
        const cards = [...list.querySelectorAll(':scope > .indexed-chat-card')];
        if (!cards.length) return;
        const { nav } = setupWorkspace(list, t('Solutions'));
        list.classList.add('focus-indexed-list');
        const groups = [
            { label: t('PendingReview'), cards: cards.filter(card => card.querySelector('.status-pill.warning')) },
            { label: t('InIndex'), cards: cards.filter(card => !card.querySelector('.status-pill.warning')) }
        ].filter(group => group.cards.length);
        const items = groups.map(group => {
            const button = addButton(nav, group.label, String(group.cards.length), false);
            return {
                button,
                show(selected) {
                    group.cards.forEach(card => card.hidden = !selected);
                    if (selected) {
                        list.querySelector('.focus-list-pane-heading')?.remove();
                        addPaneHeading(list, t('Solutions'), group.label, `${group.cards.length}`);
                    }
                }
            };
        });
        makeSelector(nav, list, items);
    }

    function setupBotTest() {
        const list = document.querySelector('.bot-test-chunk-list');
        if (!list) return;
        const chunks = [...list.querySelectorAll(':scope > .qa-compact-card')];
        if (!chunks.length) return;
        const { nav } = setupWorkspace(list, t('FoundChunks'));
        list.classList.add('focus-bot-list');
        const items = chunks.map((chunk, index) => {
            const name = chunk.querySelector('.qa-summary-main strong')?.textContent.trim() || `${t('Chunk')} ${index + 1}`;
            const button = addButton(nav, name, null, false);
            return {
                button,
                show(selected) {
                    chunk.hidden = !selected;
                    if (selected) {
                        list.querySelector('.focus-list-pane-heading')?.remove();
                        addPaneHeading(list, t('SelectedChunk'), name, `${index + 1} / ${chunks.length}`);
                    }
                }
            };
        });
        makeSelector(nav, list, items);
    }

    window.setupGroupFilters = root => root.querySelectorAll('[data-group-filter]').forEach(setupGroupFilter);

    document.addEventListener('DOMContentLoaded', () => {
        document.querySelectorAll('details:not([data-keep-open]):not(.bot-decision-trace):not(.qa-tools[open])').forEach(detail => { detail.open = false; });
        setupClientTickets();
        setupDashboard();
        setupIndexedChats();
        setupBotTest();
        window.setupGroupFilters(document);
    });
})();
