(() => {
    "use strict";
    const page = document.getElementById("DvrCompressionPage");
    const api = window.ApiClient;
    const id = "2c1aa690-6c8c-4b9a-8bdd-cd2ff573bb49";
    const form = page.querySelector("form");
    const save = form.querySelector("button");
    const inputs = form.querySelectorAll("input[name]");
    const status = page.querySelector("[role=status]");
    let config;

    async function refresh() {
        try {
            const rows = await api.getJSON(api.getUrl("DvrCompression/Jobs"));
            const body = page.querySelector("tbody");
            body.textContent = "";
            for (const job of rows) {
                const row = body.insertRow();
                for (const key of ["path", "state", "cadence", "size", "output_size", "updated_at", "error"]) {
                    row.insertCell().textContent = job[key] == null ? "" : String(job[key]);
                }
            }
            if (!rows.length) body.insertRow().insertCell().textContent = "No jobs yet.";
        } catch (error) {
            status.textContent = "Could not load jobs: " + error;
        }
    }

    page.addEventListener("pageshow", async () => {
        save.disabled = true;
        try {
            config = await api.getPluginConfiguration(id);
            for (const input of inputs) {
                if (input.type === "checkbox") input.checked = config[input.name];
                else input.value = config[input.name];
            }
            save.disabled = false;
        } catch (error) {
            status.textContent = "Could not load configuration: " + error;
        }
        await refresh();
    });
    form.addEventListener("submit", async event => {
        event.preventDefault();
        save.disabled = true;
        try {
            for (const input of inputs) {
                config[input.name] = input.type === "checkbox" ? input.checked : input.valueAsNumber;
            }
            await api.updatePluginConfiguration(id, config);
            status.textContent = "Settings saved.";
        } catch (error) {
            status.textContent = "Could not save settings: " + error;
        } finally {
            save.disabled = false;
        }
    });
    page.querySelector("#refreshCompression").addEventListener("click", refresh);
})();
