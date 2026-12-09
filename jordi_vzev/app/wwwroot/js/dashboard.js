(() => {
    let chart;
    let pendingRequest;

    const updateChartTheme = () => {
        if (!chart) return;

        const styles = getComputedStyle(document.documentElement);
        const textColor = styles.getPropertyValue('--bs-body-color').trim();
        const gridColor = styles.getPropertyValue('--bs-border-color').trim();
        chart.options.plugins.legend.labels.color = textColor;
        for (const axis of Object.values(chart.options.scales)) {
            axis.ticks.color = textColor;
            axis.grid.color = gridColor;
        }
        chart.update();
    };

    const renderChart = () => {
        if (chart) {
            chart.destroy();
            chart = undefined;
        }

        const canvas = document.getElementById('consumptionChart');
        if (!canvas || typeof Chart === 'undefined') return;

        const points = JSON.parse(canvas.dataset.points);
        const datasets = [
            { label: 'Netz kWh', data: points.map(point => point.GridKwh), backgroundColor: '#0d6efd', stack: 'consumption' },
            { label: 'PV kWh', data: points.map(point => point.PvKwh), backgroundColor: '#198754', stack: 'consumption' }
        ];
        if (canvas.dataset.hasProduction === 'true') {
            datasets.push({ label: 'PV-Erzeugung kWh', data: points.map(point => point.ProductionKwh), backgroundColor: '#fd7e14', stack: 'generation' });
        }

        chart = new Chart(canvas, {
            type: 'bar',
            data: { labels: points.map(point => point.Label), datasets },
            options: {
                responsive: true,
                maintainAspectRatio: false,
                scales: {
                    x: { stacked: true },
                    y: { stacked: true, beginAtZero: true }
                }
            }
        });
        updateChartTheme();
    };

    const loadConsumption = async (url, addHistory) => {
        if (pendingRequest) pendingRequest.abort();
        const controller = new AbortController();
        pendingRequest = controller;

        try {
            const response = await fetch(url, { signal: controller.signal });
            if (response.redirected) {
                window.location.assign(response.url);
                return;
            }
            if (!response.ok) throw new Error(`HTTP ${response.status}`);

            const html = await response.text();
            const page = new DOMParser().parseFromString(html, 'text/html');
            const content = page.getElementById('tagesverbrauch');
            const message = page.getElementById('dashboard-message');
            if (!content || !message) throw new Error('Die Dashboard-Antwort ist unvollständig.');
            if (controller.signal.aborted) return;

            const scrollY = window.scrollY;
            document.getElementById('dashboard-message').replaceWith(message);
            document.getElementById('tagesverbrauch').replaceWith(content);
            renderChart();
            if (addHistory) history.pushState(null, '', url);
            window.scrollTo(window.scrollX, scrollY);
        } catch (error) {
            if (error.name === 'AbortError') return;
            console.error('Der Verbrauch konnte nicht aktualisiert werden.', error);
            if (!addHistory) {
                window.location.reload();
                return;
            }
            const message = document.getElementById('dashboard-message');
            const alert = document.createElement('div');
            alert.className = 'alert alert-danger';
            alert.setAttribute('role', 'alert');
            alert.textContent = 'Der Verbrauch konnte nicht aktualisiert werden. Bitte versuche es erneut.';
            message.replaceChildren(alert);
        } finally {
            if (pendingRequest === controller) pendingRequest = undefined;
        }
    };

    document.addEventListener('click', event => {
        const link = event.target.closest('#tagesverbrauch .input-group a');
        if (!link || event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;

        event.preventDefault();
        const url = new URL(link.href);
        url.hash = '';
        loadConsumption(url.href, true);
    });

    window.addEventListener('popstate', () => loadConsumption(window.location.href, false));
    document.addEventListener('vzev-theme-changed', updateChartTheme);
    renderChart();
})();
