(() => {
    function mergeGroups(batch, incoming) {
        const models = new Map([...batch.children].map(group => [group.dataset.model, group]));
        for (const sourceModel of [...incoming.children]) {
            const model = models.get(sourceModel.dataset.model);
            if (!model) {
                batch.append(sourceModel);
                continue;
            }
            const body = model.querySelector('.qa-model-group-body');
            const serials = new Map([...body.children].map(group => [group.dataset.serial, group]));
            for (const sourceSerial of [...sourceModel.querySelector('.qa-model-group-body').children]) {
                const serial = serials.get(sourceSerial.dataset.serial);
                if (!serial) {
                    body.append(sourceSerial);
                    continue;
                }
                serial.querySelector('.qa-group-entries').append(...sourceSerial.querySelector('.qa-group-entries').children);
                serial.querySelector('[data-qa-group-count]').textContent = `${serial.querySelectorAll('.qa-card').length} QA`;
            }
            model.querySelector('[data-qa-group-count]').textContent = `${model.querySelectorAll('.qa-card').length} QA`;
        }
    }

    window.setupQABatches = section => {
        const pane = section.querySelector('#qa-entry-list');
        const batch = pane?.querySelector('[data-qa-batch]');
        if (!batch?.dataset.nextUrl) return;
        const retry = pane.querySelector('[data-qa-load-retry]');
        const status = pane.querySelector('[data-qa-load-status]');
        let loading = false;

        async function load() {
            if (loading || !batch.dataset.nextUrl || !pane.isConnected) return;
            loading = true;
            retry.hidden = true;
            status.hidden = false;
            let loaded = false;
            try {
                const response = await fetch(batch.dataset.nextUrl, { credentials: 'same-origin' });
                if (!response.ok) throw new Error();
                const incoming = new DOMParser().parseFromString(await response.text(), 'text/html').querySelector('[data-qa-batch]');
                if (!incoming) throw new Error();
                if (!pane.isConnected) return;
                const ids = new Set([...batch.querySelectorAll('.qa-select-entry')].map(input => input.value));
                for (const input of incoming.querySelectorAll('.qa-select-entry')) {
                    if (ids.has(input.value)) input.closest('.qa-card').remove();
                    ids.add(input.value);
                }
                batch.dataset.nextUrl = incoming.dataset.nextUrl || '';
                if (batch.dataset.qaFlat === 'true') {
                    batch.append(...incoming.children);
                } else {
                    mergeGroups(batch, incoming);
                }
                section.dispatchEvent(new Event('qa:batch-loaded'));
                loaded = true;
            } catch {
                retry.hidden = false;
            } finally {
                status.hidden = true;
                loading = false;
                if (loaded) requestAnimationFrame(loadIfNearEnd);
            }
        }

        function loadIfNearEnd() {
            if (retry.hidden && pane.scrollHeight - pane.scrollTop - pane.clientHeight < 180) {
                load();
            }
        }

        pane.addEventListener('scroll', loadIfNearEnd, { passive: true });
        retry.addEventListener('click', load);
    };

    document.addEventListener('DOMContentLoaded', () => {
        const section = document.getElementById('qa-entries-section');
        if (section) window.setupQABatches(section);
    });
})();
