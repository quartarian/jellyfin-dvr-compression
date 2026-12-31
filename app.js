(() => {
    "use strict";
    const page = document.getElementById("DvrCompressionPage");
    const api = window.ApiClient;
    const id = "2c1aa690-6c8c-4b9a-8bdd-cd2ff573bb49";
    const form = page.querySelector("form");
    const save = form.querySelector("button[type=submit]");
    const inputs = form.querySelectorAll("input[name]");
    const cutoff = page.querySelector("#dcCutoff");
    const status = page.querySelector("[role=status]");
    const list = page.querySelector("#dcWorkers");
    const editors = new Map();
    let config, timer, displayedCutoff;
    let serial = 0, generation = 0;

    function button(parent, text, action) {
        const node = document.createElement("button", "emby-button");
        node.type = "button";
        node.classList.add("raised");
        node.textContent = text;
        node.addEventListener("click", action);
        parent.appendChild(node);
        return node;
    }

    function addWorker(worker) {
        const panel = document.createElement("div");
        panel.className = "worker paperList";
        const fields = document.createElement("div");
        fields.className = "fields";
        const controls = {};
        const prefix = "dcWorker" + (++serial);
        for (const [key, label, initial, max] of [
            ["Name", "Worker name"], ["Host", "Host"], ["Port", "SSH port", 22, 65535],
            ["User", "Username"], ["PrivateKeyPath", "Key filename"], ["HostKeySha256", "Host key (SHA256:…)"],
            ["FfmpegPath", "FFmpeg executable", "ffmpeg"], ["Threads", "Threads per job", 2, 256],
            ["MaxJobs", "Maximum concurrent jobs", 1, 8]
        ]) {
            const container = document.createElement("div");
            container.className = "inputContainer";
            // Jellyfin inserts the label during upgrade. Parse only our fixed labels
            // and generated IDs here; worker data goes through DOM properties below.
            container.innerHTML = '<input is="emby-input" id="' + prefix + key +
                '" label="' + label + '" aria-label="' + label + '" type="' + (max ? "number" : "text") + '">';
            const input = container.querySelector("input");
            if (max) { input.min = 1; input.max = max; }
            input.required = key !== "HostKeySha256";
            input.value = worker[key] ?? initial ?? "";
            fields.appendChild(container);
            controls[key] = input;
        }
        panel.appendChild(fields);
        const actions = document.createElement("div");
        actions.className = "sectionTitleContainer";
        actions.innerHTML = '<label><input is="emby-checkbox" type="checkbox"><span>Enabled</span></label>';
        const enabled = actions.querySelector("input");
        enabled.id = prefix + "Enabled";
        enabled.checked = !!worker.Enabled;
        const cpuLabel = document.createElement("label");
        cpuLabel.innerHTML = '<input is="emby-checkbox" type="checkbox"><span>CPU only (ignore GPU activity)</span>';
        const cpuOnly = cpuLabel.querySelector("input");
        cpuOnly.id = prefix + "CpuOnly";
        cpuOnly.checked = !!worker.CpuOnly;
        actions.appendChild(cpuLabel);
        const message = document.createElement("p");
        message.className = "fieldDescription";
        message.setAttribute("role", "status");
        function read() {
            const result = {Enabled: enabled.checked, CpuOnly: cpuOnly.checked};
            for (const [key, input] of Object.entries(controls)) {
                result[key] = input.type === "number" ? input.valueAsNumber : input.value.trim();
            }
            return result;
        }
        let fingerprint;
        const test = button(actions, "Test", async () => {
            test.disabled = true;
            pin.hidden = true;
            message.textContent = "Testing…";
            const data = JSON.stringify(read());
            try {
                const response = await api.ajax({type: "POST", url: api.getUrl("DvrCompression/Workers/Test"),
                    dataType: "json", contentType: "application/json", data: data});
                if (data !== JSON.stringify(read())) return;
                fingerprint = response.Fingerprint;
                const load = response.Load;
                let usage = cpuOnly.checked ? "CPU reading unavailable — jobs will wait" :
                    "CPU/GPU readings unavailable — jobs will wait";
                if (load) {
                    const ready = load.Cpu <= form.elements.WorkerCpuLimit.valueAsNumber &&
                        (cpuOnly.checked || (load.Gpu != null && load.Gpu <= form.elements.WorkerGpuLimit.valueAsNumber));
                    const gpu = cpuOnly.checked ? "GPU check disabled" : `GPU ${load.Gpu}%`;
                    usage = `CPU ${load.Cpu.toFixed(1)}%, ${gpu} — ${ready ? "idle" : "busy"}`;
                }
                message.textContent = [response.Reachable ? "Connected" : "Not connected",
                    response.Reachable && usage, response.Version, response.UploadCipher, response.Error, fingerprint].filter(Boolean).join(" · ");
                pin.hidden = !fingerprint || fingerprint === controls.HostKeySha256.value;
            } catch (error) {
                message.textContent = "Test failed: " + error;
            } finally { test.disabled = false; }
        });
        const pin = button(actions, "Pin this fingerprint", () => {
            controls.HostKeySha256.value = fingerprint;
            pin.hidden = true;
            message.textContent = "Fingerprint selected. Test again, then save.";
        });
        pin.hidden = true;
        panel.addEventListener("input", () => { pin.hidden = true; message.textContent = ""; });
        button(actions, "Remove", () => { editors.delete(panel); panel.remove(); });
        panel.append(actions, message);
        list.appendChild(panel);
        editors.set(panel, read);
    }
    page.querySelector("#dcAdd").addEventListener("click", () => addWorker({}));

    function size(bytes) {
        const units = ["B", "KiB", "MiB", "GiB", "TiB"];
        let index = 0;
        while (Math.abs(bytes) >= 1024 && index < units.length - 1) {
            bytes /= 1024;
            index++;
        }
        return bytes.toLocaleString(undefined, {maximumFractionDigits: 2}) + " " + units[index];
    }

    function jobAction(cell, job) {
        const action = job.state === "queued" ? "Skip" :
            ["failed", "skipped"].includes(job.state) ? "Retry" : null;
        if (!action) return;
        const control = button(cell, action, async () => {
            control.disabled = true;
            try {
                await api.ajax({type: "POST", url: api.getUrl("DvrCompression/Jobs/" + job.job_id + "/" + action)});
                status.textContent = action === "Skip" ? "Job skipped." : "Job queued for the next eligible scan.";
            } catch (error) {
                status.textContent = action + " failed. The job may have changed state.";
            } finally {
                control.disabled = false;
                await refresh();
            }
        });
    }

    async function refresh() {
        const current = generation;
        try {
            const [rows, saved] = await Promise.all([
                api.getJSON(api.getUrl("DvrCompression/Jobs")),
                api.getJSON(api.getUrl("DvrCompression/SavedBytes"))
            ]);
            if (current !== generation) return;
            page.querySelector("#dcSavings").textContent = "Total space saved: " + size(saved);
            const body = page.querySelector("tbody");
            body.textContent = "";
            for (const job of rows) {
                const row = body.insertRow();
                for (const key of ["path", "state", "worker", "progress", "cadence", "captions", "size", "output_size", "saved_bytes", "updated_at", "error"]) {
                    const value = key === "state" && job.state === "staged" && job.publish_intent === 1
                        ? "staged — Waiting to publish when playback and recording are idle" : job[key];
                    const bytes = ["size", "output_size", "saved_bytes"].includes(key);
                    row.insertCell().textContent = value == null ? "" : bytes ? size(value) : String(value) + (key === "progress" ? "%" : "");
                    if (key === "state") jobAction(row.insertCell(), job);
                }
            }
            if (!rows.length) body.insertRow().insertCell().textContent = "No jobs yet.";
        } catch (error) {
            if (current === generation) status.textContent = "Could not load jobs: " + error;
        }
    }

    // Both 12.4 layouts dispatch view events; the page aliases are optional.
    page.addEventListener("viewshow", async () => {
        const current = ++generation;
        clearInterval(timer);
        timer = setInterval(refresh, 15000);
        save.disabled = true;
        try {
            const loaded = await api.getPluginConfiguration(id);
            if (current !== generation) return;
            config = loaded;
            const utc = new Date(config.CompressRecordedAfter);
            cutoff.value = new Date(utc.getTime() - utc.getTimezoneOffset() * 60000).toISOString().slice(0, 19);
            displayedCutoff = cutoff.value;
            list.textContent = "";
            editors.clear();
            for (const worker of config.Workers || []) addWorker(worker);
            for (const input of inputs) {
                if (input.type === "checkbox") input.checked = config[input.name];
                else input.value = config[input.name];
            }
            save.disabled = false;
        } catch (error) {
            if (current !== generation) return;
            status.textContent = "Could not load configuration: " + error;
        }
        await refresh();
    });
    page.addEventListener("viewhide", () => {
        generation++;
        clearInterval(timer);
    });
    form.addEventListener("submit", async event => {
        event.preventDefault();
        save.disabled = true;
        try {
            config.Workers = Array.from(editors.values(), read => read());
            const names = new Set(["local"]);
            for (const worker of config.Workers) {
                const name = worker.Name.toLowerCase();
                if (!name || names.has(name)) throw new Error("Use unique worker names other than local.");
                if (worker.Enabled && !worker.HostKeySha256) throw new Error("Pin each enabled worker's fingerprint.");
                names.add(name);
            }
            for (const input of inputs) {
                config[input.name] = input.type === "checkbox" ? input.checked : input.valueAsNumber;
            }
            // Preserve the server's full timestamp (including fractional seconds) on unrelated edits.
            const localValue = cutoff.value;
            const updated = Object.assign({}, config);
            if (localValue !== displayedCutoff) updated.CompressRecordedAfter = new Date(localValue).toISOString();
            await api.updatePluginConfiguration(id, updated);
            config = updated;
            displayedCutoff = localValue;
            status.textContent = "Settings saved.";
        } catch (error) {
            status.textContent = "Could not save settings: " + error;
        } finally {
            save.disabled = false;
        }
    });
    page.querySelector("#refreshCompression").addEventListener("click", refresh);
})();
