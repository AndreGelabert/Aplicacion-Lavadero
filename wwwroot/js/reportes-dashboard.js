(() => {
    function formatIsoDate(date) {
        const y = date.getFullYear();
        const m = String(date.getMonth() + 1).padStart(2, '0');
        const d = String(date.getDate()).padStart(2, '0');
        return `${y}-${m}-${d}`;
    }

    function parseIsoDate(value) {
        if (!value || !/^\d{4}-\d{2}-\d{2}$/.test(value)) return null;
        const [y, m, d] = value.split('-').map(Number);
        return new Date(y, m - 1, d);
    }

    function formatDisplayAr(iso) {
        if (!iso || !/^\d{4}-\d{2}-\d{2}$/.test(iso)) return iso;
        const [y, m, d] = iso.split('-');
        return `${d}/${m}/${y}`;
    }

    document.querySelectorAll('[data-date-filter-form]').forEach(form => {
        const desdeInput = form.querySelector('input[name="desde"]');
        const hastaInput = form.querySelector('input[name="hasta"]');
        const errorBox = form.querySelector('[data-date-filter-error]');
        if (!desdeInput || !hastaInput) return;

        const minIso = form.getAttribute('data-min-date') || '';
        const maxIso = form.getAttribute('data-max-date') || '';

        function showError(msg) {
            if (!errorBox) return;
            errorBox.textContent = msg;
            errorBox.classList.remove('hidden');
        }

        function clearError() {
            if (!errorBox) return;
            errorBox.textContent = '';
            errorBox.classList.add('hidden');
        }

        function validate() {
            clearError();
            if (desdeInput.value && hastaInput.value && desdeInput.value > hastaInput.value) {
                showError('La fecha Desde no puede ser posterior a la fecha Hasta.');
                return false;
            }
            if (minIso && desdeInput.value && desdeInput.value < minIso) {
                showError(`No existen registros anteriores al ${formatDisplayAr(minIso)}.`);
                return false;
            }
            return true;
        }

        desdeInput.addEventListener('change', validate);
        hastaInput.addEventListener('change', validate);
        form.addEventListener('submit', e => {
            if (!validate()) e.preventDefault();
        });

        form.querySelectorAll('[data-date-preset]').forEach(btn => {
            btn.addEventListener('click', () => {
                const preset = btn.getAttribute('data-date-preset');
                const hoy = parseIsoDate(maxIso) || new Date();
                let desde = new Date(hoy);
                let hasta = new Date(hoy);

                if (preset === 'este-mes') {
                    desde = new Date(hoy.getFullYear(), hoy.getMonth(), 1);
                } else if (preset === '7d') {
                    desde.setDate(hoy.getDate() - 6);
                } else if (preset === '30d') {
                    desde.setDate(hoy.getDate() - 29);
                } else if (preset === 'mes-anterior') {
                    desde = new Date(hoy.getFullYear(), hoy.getMonth() - 1, 1);
                    hasta = new Date(hoy.getFullYear(), hoy.getMonth(), 0);
                } else if (preset === 'todo') {
                    desde = parseIsoDate(minIso) || new Date(hoy.getFullYear(), hoy.getMonth(), 1);
                }

                let desdeIso = formatIsoDate(desde);
                let hastaIso = formatIsoDate(hasta);
                if (minIso && desdeIso < minIso) desdeIso = minIso;
                if (maxIso && hastaIso > maxIso) hastaIso = maxIso;
                if (desdeIso > hastaIso) desdeIso = hastaIso;

                desdeInput.value = desdeIso;
                hastaInput.value = hastaIso;
                if (validate()) form.submit();
            });
        });
    });

    document.querySelectorAll('[data-chart-switcher]').forEach(container => {
        const buttons = container.querySelectorAll('[data-chart-mode-btn]');
        const panels = container.querySelectorAll('[data-chart-mode-panel]');
        buttons.forEach(btn => {
            btn.addEventListener('click', () => {
                const mode = btn.getAttribute('data-chart-mode-btn');
                buttons.forEach(b => {
                    const active = b === btn;
                    b.setAttribute('aria-pressed', active ? 'true' : 'false');
                    b.classList.toggle('bg-blue-600', active);
                    b.classList.toggle('text-white', active);
                    b.classList.toggle('border-blue-600', active);
                    b.classList.toggle('bg-white', !active);
                    b.classList.toggle('dark:bg-gray-800', !active);
                    b.classList.toggle('text-gray-700', !active);
                    b.classList.toggle('dark:text-gray-200', !active);
                    b.classList.toggle('border-gray-300', !active);
                    b.classList.toggle('dark:border-gray-600', !active);
                });
                panels.forEach(p => {
                    p.classList.toggle('hidden', p.getAttribute('data-chart-mode-panel') !== mode);
                });
            });
        });
    });
})();
