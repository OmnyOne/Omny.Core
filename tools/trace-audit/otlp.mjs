/** Decodes an OTLP/HTTP protobuf trace export into plain spans, keeping only what the audit needs. */
export function decodeTraceExport(buffer) {
    const spans = [];
    for (const resourceSpans of messages(buffer, 1)) {
        const resource = messages(resourceSpans, 1)[0];
        const service = resource ? attributes(resource, 1)["service.name"] : undefined;
        for (const scopeSpans of messages(resourceSpans, 2))
            for (const span of messages(scopeSpans, 2))
                spans.push(decodeSpan(span, service));
    }
    return spans;
}

function decodeSpan(buffer, service) {
    const span = { service, traceId: "", spanId: "", parentSpanId: "", name: "", kind: 0, start: 0, duration: 0, attributes: {} };
    let started = 0n;
    for (const { number, value } of fields(buffer)) {
        switch (number) {
            case 1: span.traceId = value.toString("hex"); break;
            case 2: span.spanId = value.toString("hex"); break;
            case 4: span.parentSpanId = value.toString("hex"); break;
            case 5: span.name = value.toString("utf8"); break;
            case 6: span.kind = Number(value); break;
            case 7: started = value.readBigUInt64LE(); span.start = Number(started / 1000n) / 1000; break;
            case 8: span.duration = Number(value.readBigUInt64LE() - started) / 1e6; break;
            case 9: addAttribute(span.attributes, value); break;
        }
    }
    return span;
}

function attributes(buffer, field) {
    const result = {};
    for (const item of messages(buffer, field)) addAttribute(result, item);
    return result;
}

function addAttribute(target, buffer) {
    let key = "";
    let content;
    for (const { number, value } of fields(buffer)) {
        if (number === 1) key = value.toString("utf8");
        else if (number === 2) content = anyValue(value);
    }
    if (content !== undefined) target[key] = content;
}

function anyValue(buffer) {
    for (const { number, value } of fields(buffer)) {
        if (number === 1) return value.toString("utf8");
        if (number === 2) return value !== 0n;
        if (number === 3) return Number(BigInt.asIntN(64, value));
        if (number === 4) return value.readDoubleLE();
    }
    return undefined;
}

function messages(buffer, field) {
    return [...fields(buffer)].filter(item => item.number === field).map(item => item.value);
}

function* fields(buffer) {
    let offset = 0;
    const varint = () => {
        let result = 0n;
        for (let shift = 0n; ; shift += 7n) {
            if (offset >= buffer.length) throw new Error("The trace export is truncated.");
            const byte = buffer[offset++];
            result |= BigInt(byte & 0x7f) << shift;
            if (byte < 0x80) return result;
        }
    };
    const bytes = length => {
        if (offset + length > buffer.length) throw new Error("The trace export is truncated.");
        return buffer.subarray(offset, offset += length);
    };
    while (offset < buffer.length) {
        const tag = Number(varint());
        const number = tag >>> 3;
        switch (tag & 7) {
            case 0: yield { number, value: varint() }; break;
            case 1: yield { number, value: bytes(8) }; break;
            case 2: yield { number, value: bytes(Number(varint())) }; break;
            case 5: yield { number, value: bytes(4) }; break;
            default: throw new Error(`Unsupported protobuf wire type ${tag & 7}.`);
        }
    }
}
