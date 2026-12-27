/** The install menu without its release row, so that the picture of the website does not get old (#978). */
export const withoutRelease = (screen) => screen.split('\n').filter((line) => !/\bRelease\b.*v\d+\.\d+\.\d+/.test(line.replace(/\x1b\[[0-9;]*m/g, ''))).join('\n');
