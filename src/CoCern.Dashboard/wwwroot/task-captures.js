function element(tag, text) {
    const node = document.createElement(tag);
    if (text !== undefined) node.textContent = text;
    return node;
}

function button(label, run) {
    const node = element("button", label);
    node.type = "button";
    node.addEventListener("click", run);
    return node;
}

function paint(canvas, image, pins, start) {
    canvas.width = image.width;
    canvas.height = image.height;
    const ctx = canvas.getContext("2d");
    ctx.drawImage(image, 0, 0);
    const size = Math.max(18, Math.round(image.width / 55));
    ctx.lineWidth = Math.max(2, size / 8);
    ctx.font = "bold " + size + "px sans-serif";
    for (const [index, pin] of pins.entries()) {
        ctx.strokeStyle = "#ffb300";
        ctx.strokeRect(pin.x, pin.y, pin.width, pin.height);
        ctx.fillStyle = "#211b0b";
        const label = String(index + 1);
        const badgeWidth = Math.ceil(ctx.measureText(label).width) + 6;
        const x = Math.max(0, Math.min(pin.x, image.width - badgeWidth));
        const y = Math.max(0, Math.min(pin.y, image.height - size - 4));
        ctx.fillRect(x, y, badgeWidth, size + 4);
        ctx.fillStyle = "#fff";
        ctx.fillText(label, x + 3, y + size);
    }
    if (start) {
        ctx.fillStyle = "#ffb300";
        ctx.fillRect(start.x - 3, start.y - 3, 7, 7);
    }
}

function frame() {
    const canvas = element("canvas");
    canvas.style.maxWidth = "100%";
    canvas.style.height = "auto";
    canvas.style.display = "block";
    return canvas;
}

class TaskCaptures extends HTMLElement {
    connectedCallback() {
        this.lifetime = new AbortController();
        const params = new URLSearchParams({ repositoryId: this.dataset.repository, boardId: this.dataset.board, taskId: this.dataset.task });
        this.endpoint = "api/task-captures?" + params;
        const section = element("details");
        section.append(element("summary", "Annotated screenshots"));
        this.list = element("div");
        this.status = element("p");
        this.status.setAttribute("role", "status");
        section.append(this.list, this.status);
        section.addEventListener("toggle", () => {
            if (section.open && !this.loaded) this.refresh();
        });
        const label = element("label", "Add a screenshot ");
        const file = element("input");
        file.type = "file";
        file.accept = "image/png,image/jpeg,image/webp";
        label.append(file);
        this.editor = element("div");
        file.addEventListener("change", () => this.edit(file.files[0], file));
        section.append(label, this.editor);
        this.replaceChildren(section);
    }

    disconnectedCallback() {
        this.lifetime?.abort();
        this.image?.close();
        this.image = null;
    }

    async refresh() {
        this.loaded = true;
        try {
            const response = await fetch(this.endpoint, { signal: this.lifetime.signal });
            if (!response.ok) throw new Error("Screenshots unavailable.");
            const captures = await response.json();
            this.list.replaceChildren();
            if (!captures.length) this.list.append(element("p", "No annotated screenshots."));
            for (const entry of captures) {
                const detail = element("details");
                detail.append(element("summary", entry.author + " · " + new Date(entry.createdAt).toLocaleString()));
                const url = this.endpoint + "&id=" + encodeURIComponent(entry.id);
                const notes = element("ol");
                for (const pin of entry.pins) notes.append(element("li", pin.note));
                const canvas = frame();
                canvas.setAttribute("aria-label", "Screenshot marked with the numbered notes below");
                detail.append(canvas, notes);
                detail.addEventListener("toggle", async () => {
                    if (!detail.open || canvas.dataset.loaded) return;
                    try {
                        const image = new Image();
                        image.src = url;
                        await image.decode();
                        paint(canvas, image, entry.pins);
                        canvas.dataset.loaded = "true";
                    } catch { this.status.textContent = "Could not load this screenshot. Close and reopen it to retry."; }
                });
                this.list.append(detail);
            }
        } catch (error) {
            if (error.name === "AbortError") return;
            this.loaded = false;
            this.status.textContent = "Could not load screenshots. Close and reopen the section to retry.";
        }
    }

    async edit(file, picker) {
        this.image?.close();
        this.image = null;
        this.editor.replaceChildren();
        if (!file) return;
        if (file.size > 16 * 1024 * 1024) { this.status.textContent = "Choose a screenshot smaller than 16 MiB."; return; }
        let image;
        try { image = await createImageBitmap(file); }
        catch { this.status.textContent = "This image could not be opened."; return; }
        if (!this.isConnected || picker.files[0] !== file) { image.close(); return; }
        if (image.width > 8192 || image.height > 8192 || image.width * image.height > 16777216) {
            image.close();
            this.status.textContent = "Crop the screenshot to 16 megapixels or less, with each side at most 8192 pixels.";
            return;
        }
        this.image = image;
        this.status.textContent = "";
        const pins = [];
        let start;
        const canvas = frame();
        const note = element("input");
        note.maxLength = 512;
        const label = element("label", "Pin note ");
        label.append(note);
        const notes = element("ol");
        const coordinates = ["Left", "Top", "Width", "Height"].map((name, index) => {
            const field = element("input");
            field.type = "number";
            field.min = index < 2 ? 0 : 1;
            field.max = index % 2 === 0 ? image.width : image.height;
            field.style.width = "6em";
            const label = element("label", name + " ");
            label.append(field);
            return { field, label };
        });
        canvas.addEventListener("click", event => {
            const box = canvas.getBoundingClientRect();
            const x = Math.max(0, Math.min(image.width - 1, Math.floor((event.clientX - box.left) * image.width / box.width)));
            const y = Math.max(0, Math.min(image.height - 1, Math.floor((event.clientY - box.top) * image.height / box.height)));
            if (!start) { start = { x, y }; paint(canvas, image, pins, start); return; }
            const bounds = [Math.min(start.x, x), Math.min(start.y, y), Math.abs(x - start.x) + 1, Math.abs(y - start.y) + 1];
            coordinates.forEach(({ field }, i) => field.value = bounds[i]);
            start = null;
            paint(canvas, image, pins);
            note.focus();
        });
        const add = button("Add pin", () => {
            const [x, y, width, height] = coordinates.map(({ field }) => field.valueAsNumber);
            if (!note.value.trim() || ![x, y, width, height].every(Number.isSafeInteger) || x < 0 || y < 0 ||
                width <= 0 || height <= 0 || x + width > image.width || y + height > image.height || pins.length >= 16) {
                this.status.textContent = "Enter a note and a rectangle inside the screenshot. Each capture holds up to 16 pins.";
                return;
            }
            pins.push({ x, y, width, height, note: note.value.trim() });
            notes.append(element("li", note.value.trim()));
            note.value = "";
            coordinates.forEach(({ field }) => field.value = "");
            start = null;
            paint(canvas, image, pins);
            this.status.textContent = "";
        });
        const undo = button("Remove last pin", () => {
            pins.pop();
            notes.lastElementChild?.remove();
            start = null;
            paint(canvas, image, pins);
        });
        const save = button("Save annotated screenshot", async () => {
            if (!pins.length) { this.status.textContent = "Add a pin first."; return; }
            if (note.value.trim() || start || coordinates.some(({ field }) => field.value)) {
                this.status.textContent = "Finish adding the current pin, or clear its coordinates and note.";
                return;
            }
            save.disabled = add.disabled = undo.disabled = picker.disabled = true;
            try {
                const original = frame();
                paint(original, image, []);
                const png = original.toDataURL("image/png").split(",")[1];
                if (png.length > Math.ceil(2 * 1024 * 1024 / 3) * 4) throw new Error("Crop the screenshot so its PNG is at most 2 MiB.");
                const response = await fetch(this.endpoint, { method: "POST", headers: { "Content-Type": "application/json" },
                    body: JSON.stringify({ png, pins }), signal: this.lifetime.signal });
                if (!response.ok) throw new Error(response.status === 409 ? "This task has reached its 16-capture limit." :
                    response.status === 403 ? "An authorized dashboard administrator is required to save captures." : "Could not save the capture. Your pins are available to retry.");
                picker.value = "";
                this.editor.replaceChildren();
                image.close();
                this.image = null;
                this.status.textContent = "Screenshot saved.";
                await this.refresh();
            } catch (error) { if (error.name !== "AbortError") this.status.textContent = error.message; }
            finally { save.disabled = add.disabled = undo.disabled = picker.disabled = false; }
        });
        paint(canvas, image, []);
        this.editor.append(element("p", "Select two opposite corners on the screenshot or enter pixel coordinates, then add a note."), canvas,
            ...coordinates.map(item => item.label), label, add, undo, notes, save);
    }
}
customElements.define("task-captures", TaskCaptures);
