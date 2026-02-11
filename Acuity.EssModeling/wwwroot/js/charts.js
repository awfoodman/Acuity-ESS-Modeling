// Charts.js — Chart.js interop for ESS Modeling

// Global helper for triggering file input clicks from Blazor
window.triggerFileInput = function (wrapperId) {
    var wrapper = document.getElementById(wrapperId);
    if (wrapper) {
        var input = wrapper.querySelector('input[type="file"]');
        if (input) input.click();
    }
};

window.EssCharts = {
    /**
     * Render a multi-series line chart (load, PV, battery, net demand).
     * Supports optional second y-axis for SOC % and horizontal annotation lines.
     * @param {string} canvasId - DOM id of the <canvas> element.
     * @param {object} data - { labels, datasets, yAxisLabel, annotations? }
     *   annotations: [{ value, color, label, dash? }]
     */
    renderDispatchChart: function (canvasId, data) {
        const ctx = document.getElementById(canvasId);
        if (!ctx) return;

        // Destroy existing chart on same canvas
        if (ctx._essChart) {
            ctx._essChart.destroy();
        }

        const hasY1 = data.datasets.some(ds => ds.yAxisID === 'y1');

        const datasets = data.datasets.map(ds => ({
            label: ds.label,
            data: ds.data,
            borderColor: ds.color,
            backgroundColor: ds.color + '33', // 20% opacity fill
            borderWidth: ds.borderWidth || 1.5,
            pointRadius: 0,
            tension: 0.2,
            fill: ds.fill || false,
            borderDash: ds.borderDash || [],
            yAxisID: ds.yAxisID || 'y',
            order: ds.order || 0
        }));

        // Build horizontal annotation lines as additional flat datasets
        if (data.annotations) {
            data.annotations.forEach((ann, i) => {
                datasets.push({
                    label: ann.label,
                    data: new Array(data.labels.length).fill(ann.value),
                    borderColor: ann.color,
                    backgroundColor: 'transparent',
                    borderWidth: 2,
                    borderDash: [8, 4],
                    pointRadius: 0,
                    fill: false,
                    yAxisID: 'y',
                    order: -1  // draw on top
                });
            });
        }

        const scales = {
            x: {
                ticks: { color: '#666', maxTicksLimit: 24 },
                grid: { color: 'rgba(255,255,255,0.04)' }
            },
            y: {
                title: {
                    display: true,
                    text: data.yAxisLabel || 'kW',
                    color: '#888'
                },
                ticks: { color: '#666' },
                grid: { color: 'rgba(255,255,255,0.04)' }
            }
        };

        if (hasY1) {
            scales.y1 = {
                position: 'right',
                title: {
                    display: true,
                    text: 'SOC %',
                    color: '#888'
                },
                min: 0,
                max: 100,
                ticks: { color: '#666', callback: v => v + '%' },
                grid: { drawOnChartArea: false }
            };
        }

        ctx._essChart = new Chart(ctx, {
            type: 'line',
            data: {
                labels: data.labels,
                datasets: datasets
            },
            options: {
                responsive: true,
                maintainAspectRatio: false,
                interaction: {
                    mode: 'index',
                    intersect: false
                },
                plugins: {
                    legend: {
                        labels: {
                            color: '#b3b3b3',
                            font: { size: 11 },
                            usePointStyle: true
                        }
                    },
                    tooltip: {
                        backgroundColor: 'rgba(10, 10, 10, 0.95)',
                        borderColor: '#333',
                        borderWidth: 1,
                        titleColor: '#f5f5f5',
                        bodyColor: '#b3b3b3',
                        cornerRadius: 8,
                        callbacks: {
                            label: function (ctx) {
                                let val = ctx.parsed.y;
                                if (ctx.dataset.yAxisID === 'y1') return ctx.dataset.label + ': ' + val + '%';
                                return ctx.dataset.label + ': ' + val.toLocaleString() + ' kW';
                            }
                        }
                    }
                },
                scales: scales
            }
        });
    },

    /**
     * Render a battery dispatch chart with dual zero-aligned y-axes.
     * Left axis: Battery Power (kW). Right axis: SOC (%).
     * @param {string} canvasId
     * @param {object} data - { labels, batteryKw[], socPercent[] }
     */
    renderBatteryChart: function (canvasId, data) {
        const ctx = document.getElementById(canvasId);
        if (!ctx) return;

        if (ctx._essChart) {
            ctx._essChart.destroy();
        }

        // Compute kW range including PV
        const allKw = [...data.batteryKw, ...(data.pvKw || [])];
        const kwMin = Math.min(0, ...allKw);
        const kwMax = Math.max(0, ...allKw);
        const kwPad = (kwMax - kwMin) * 0.1 || 50;
        const yMin = kwMin - kwPad;
        const yMax = kwMax + kwPad;

        // Zero-align SOC axis: compute where 0 sits on kW axis
        const zeroFrac = (0 - yMin) / (yMax - yMin);
        const socMax = Math.min(100, Math.max(100, ...data.socPercent));
        const socMin = -(zeroFrac / (1 - zeroFrac)) * socMax;

        const datasets = [
            {
                label: 'Solar PV',
                data: data.pvKw || [],
                borderColor: '#7cb342',
                backgroundColor: '#7cb34233',
                borderWidth: 1.5,
                pointRadius: 0,
                tension: 0.2,
                fill: true,
                yAxisID: 'y',
                order: 2
            },
            {
                label: 'Battery Power',
                data: data.batteryKw,
                borderColor: '#f5b041',
                backgroundColor: '#f5b04133',
                borderWidth: 1.5,
                pointRadius: 0,
                tension: 0.2,
                fill: true,
                yAxisID: 'y',
                order: 1
            },
            {
                label: 'SOC %',
                data: data.socPercent,
                borderColor: '#e040fb',
                backgroundColor: 'transparent',
                borderWidth: 1.5,
                borderDash: [6, 3],
                pointRadius: 0,
                tension: 0.2,
                fill: false,
                yAxisID: 'y1',
                order: 0
            }
        ];

        ctx._essChart = new Chart(ctx, {
            type: 'line',
            data: {
                labels: data.labels,
                datasets: datasets
            },
            options: {
                responsive: true,
                maintainAspectRatio: false,
                interaction: { mode: 'index', intersect: false },
                plugins: {
                    legend: {
                        labels: { color: '#b3b3b3', font: { size: 11 }, usePointStyle: true }
                    },
                    tooltip: {
                        backgroundColor: 'rgba(10, 10, 10, 0.95)',
                        borderColor: '#333', borderWidth: 1,
                        titleColor: '#f5f5f5', bodyColor: '#b3b3b3',
                        cornerRadius: 8,
                        callbacks: {
                            label: function (c) {
                                let v = c.parsed.y;
                                if (c.dataset.yAxisID === 'y1') return c.dataset.label + ': ' + v.toFixed(1) + '%';
                                return c.dataset.label + ': ' + v.toLocaleString() + ' kW';
                            }
                        }
                    }
                },
                scales: {
                    x: {
                        ticks: { color: '#666', maxTicksLimit: 24 },
                        grid: { color: 'rgba(255,255,255,0.04)' }
                    },
                    y: {
                        min: yMin,
                        max: yMax,
                        title: { display: true, text: 'Power (kW)', color: '#888' },
                        ticks: { color: '#666' },
                        grid: { color: 'rgba(255,255,255,0.04)' }
                    },
                    y1: {
                        position: 'right',
                        min: socMin,
                        max: socMax,
                        title: { display: true, text: 'SOC %', color: '#888' },
                        ticks: { color: '#666', callback: v => v >= 0 ? v.toFixed(0) + '%' : '' },
                        grid: { drawOnChartArea: false }
                    }
                }
            }
        });
    },

    /**
     * Render a bar chart for monthly cost/savings comparison.
     */
    renderMonthlyChart: function (canvasId, data) {
        const ctx = document.getElementById(canvasId);
        if (!ctx) return;

        if (ctx._essChart) {
            ctx._essChart.destroy();
        }

        const datasets = data.datasets.map(ds => ({
            label: ds.label,
            data: ds.data,
            backgroundColor: ds.color,
            borderRadius: 4
        }));

        ctx._essChart = new Chart(ctx, {
            type: 'bar',
            data: {
                labels: data.labels,
                datasets: datasets
            },
            options: {
                responsive: true,
                maintainAspectRatio: false,
                plugins: {
                    legend: {
                        labels: {
                            color: '#b3b3b3',
                            font: { size: 12 }
                        }
                    }
                },
                scales: {
                    x: {
                        ticks: { color: '#666' },
                        grid: { color: 'rgba(255,255,255,0.04)' }
                    },
                    y: {
                        title: {
                            display: true,
                            text: data.yAxisLabel || '$',
                            color: '#888'
                        },
                        ticks: { color: '#666' },
                        grid: { color: 'rgba(255,255,255,0.04)' }
                    }
                }
            }
        });
    },

    /**
     * Destroy a chart instance.
     */
    destroyChart: function (canvasId) {
        const ctx = document.getElementById(canvasId);
        if (ctx && ctx._essChart) {
            ctx._essChart.destroy();
            ctx._essChart = null;
        }
    }
};
